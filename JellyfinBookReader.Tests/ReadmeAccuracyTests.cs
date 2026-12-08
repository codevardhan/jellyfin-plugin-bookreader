using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using JellyfinBookReader.Api;
using JellyfinBookReader.Configuration;
using JellyfinBookReader.Dto;
using JellyfinBookReader.Services;
using JellyfinBookReader.Utils;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JellyfinBookReader.Tests;

/// <summary>
/// Pins the README to the code it describes.
///
/// The README is the only documentation this plugin ships, and every one of its claims
/// is a promise to someone writing a client against the API. It drifts silently: the
/// badges advertised Jellyfin 10.11 and .NET 9 for a release that targeted 12.x and
/// .NET 10, the configuration table listed three of seven settings, and two whole
/// endpoint groups — page streaming and client data — went undocumented through the
/// releases that introduced them.
///
/// Nothing here checks prose. Each test derives its expectation from the code, so the
/// only way to satisfy it is to describe what actually ships.
/// </summary>
public class ReadmeAccuracyTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static readonly string Readme =
        File.ReadAllText(Path.Combine(RepoRoot, "README.md"));

    /// <summary>
    /// README with every non-alphanumeric character stripped, so a lookup is immune to
    /// the table formatting, hyphens and casing a human would reasonably change.
    /// </summary>
    private static readonly string Flattened =
        Regex.Replace(Readme, "[^a-zA-Z0-9]", string.Empty).ToLowerInvariant();

    //  Badges

    [Fact]
    public void Badges_NameTheJellyfinVersionThePluginTargets()
    {
        // The specific failure this exists for: 2.0.0.0 shipped with targetAbi 12.0.0.0
        // behind a badge still reading "Jellyfin 10.11+", pointing every 10.11 user at a
        // build that cannot load on their server.
        var major = BuildYaml("targetAbi").Split('.')[0];

        Assert.Contains($"Jellyfin-{major}.x", Readme, StringComparison.Ordinal);
        Assert.DoesNotContain("Jellyfin-10.11", Readme, StringComparison.Ordinal);
    }

    [Fact]
    public void Badges_NameTheFrameworkTheProjectIsBuiltAgainst()
    {
        var version = BuildYaml("framework").Replace("net", string.Empty, StringComparison.Ordinal);

        Assert.Contains($".NET-{version}", Readme, StringComparison.Ordinal);
    }

    [Fact]
    public void Prerequisites_NameTheSdkMajorPinnedInGlobalJson()
    {
        // global.json pins an exact SDK; a contributor following the README should be
        // sent to the same major, not to whichever one the README was written against.
        var major = BuildYaml("framework")
            .Replace("net", string.Empty, StringComparison.Ordinal)
            .Split('.')[0];

        Assert.Contains($".NET {major} SDK", Section("## Development"), StringComparison.Ordinal);
    }

    //  Installation

    [Fact]
    public void Installation_WarnsThatOlderServersNeedTheOlderRelease()
    {
        // 2.0.0.0 will not load on 10.11.x. Without this the only signal a 10.11 user
        // gets is a plugin that reports "Failed" after a restart.
        var install = Section("## Installation");

        Assert.Contains("1.2.0.1", install, StringComparison.Ordinal);
        Assert.Contains("10.11", install, StringComparison.Ordinal);
    }

    //  Configuration

    [Theory]
    [MemberData(nameof(Settings))]
    public void Configuration_DocumentsEverySetting(string setting)
    {
        // An undocumented setting is one an admin never knows to turn. Four of the
        // seven — the warm-up and cache knobs — were missing from the table entirely.
        Assert.Contains(setting.ToLowerInvariant(), Flattened, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Settings))]
    public void Configuration_DocumentsTheRealDefaultForEverySetting(string setting)
    {
        // A documented default that disagrees with the code is worse than none: it is
        // the number an admin will reason about without ever opening the page.
        var expected = typeof(PluginConfiguration).GetProperty(setting)!
            .GetValue(new PluginConfiguration())!
            .ToString()!;

        var row = ConfigurationRowFor(setting);

        Assert.Contains(expected, Cells(row)[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Configuration_DocumentsNoSettingThatDoesNotExist()
    {
        // A row for a removed setting sends admins looking for a control that is no
        // longer on the page.
        var documented = ConfigurationRows().Select(r => Normalize(Cells(r)[0]));

        Assert.All(documented, name => Assert.Contains(
            name, SettingNames.Select(s => s.ToLowerInvariant())));
    }

    //  API reference

    [Theory]
    [MemberData(nameof(Routes))]
    public void ApiReference_DocumentsEveryEndpoint(string route)
    {
        // Page streaming and client data were both released with no README entry at
        // all, so the only way to discover them was to read the controller.
        Assert.Contains($"`{route}`", Readme, StringComparison.Ordinal);
    }

    [Fact]
    public void ApiReference_DocumentsNoEndpointThatDoesNotExist()
    {
        // The endpoint tables are the authoritative list a client author works from;
        // a row for a route that no longer exists is a client bug waiting to happen.
        // Prose around them may refer to a route in shorthand, so only rows count.
        var documented = TableRows(Section("## API Reference"))
            .Select(Cells)
            .Where(c => c.Count >= 2 && c[1].StartsWith('`'))  // skips each table's header
            .Select(c => c[1].Trim('`'))
            .Distinct(StringComparer.Ordinal);

        Assert.All(documented, r => Assert.Contains(r, RouteTemplates()));
    }

    [Fact]
    public void ApiReference_StatesTheBasePathTheControllerIsMountedAt()
    {
        var route = typeof(BookReaderController)
            .GetCustomAttribute<RouteAttribute>()!.Template
            .Replace("[controller]", "BookReader", StringComparison.Ordinal);

        Assert.Contains($"/{route}", Readme, StringComparison.Ordinal);
    }

    [Fact]
    public void ApiReference_DocumentsTheBatchLimitTheControllerEnforces()
    {
        // Both batch endpoints reject anything larger; a client that trusts a stale
        // number in the README gets a 400 it did not plan for.
        Assert.Contains(
            $"up to {PayloadLimits.BatchMaxItems} books", Readme, StringComparison.Ordinal);
    }

    //  Supported formats

    [Theory]
    [MemberData(nameof(Extensions))]
    public void Formats_ListEveryExtensionTheServerWillServe(string extension)
    {
        Assert.Contains($"`{extension}`", Readme, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Extensions))]
    public void Formats_GiveTheMimeTypeTheServerActuallySends(string extension)
    {
        Assert.Contains(
            MimeTypeHelper.GetMimeType($"book{extension}"),
            FormatRowFor(extension),
            StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Extensions))]
    public void Formats_MarkStreamingAvailabilityTheWayTheFactoryResolvesIt(string extension)
    {
        // The capability matrix is the one place a client author learns whether to
        // offer an in-app reader or only a download button for a given format.
        var streamable = Factory().IsStreamable($"book{extension}");
        var cell = Cells(FormatRowFor(extension))[3];

        if (streamable)
            Assert.DoesNotContain("No", cell, StringComparison.Ordinal);
        else
            Assert.Contains("No", cell, StringComparison.Ordinal);
    }

    [Fact]
    public void Formats_StateThatTextPdfsCarryNoPageImage()
    {
        // PdfStreamingService extracts embedded images and does not rasterise, so a
        // born-digital PDF reports a page count and then 404s on every page. Without
        // this stated, that reads as a bug rather than a documented trade-off.
        var section = Section("## Supported Formats");

        Assert.Contains("rasteris", section, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("404", section, StringComparison.Ordinal);
    }

    //  Helpers

    public static TheoryData<string> Settings()
    {
        var data = new TheoryData<string>();
        foreach (var name in SettingNames)
            data.Add(name);
        return data;
    }

    public static TheoryData<string> Routes()
    {
        var data = new TheoryData<string>();
        foreach (var route in RouteTemplates())
            data.Add(route);
        return data;
    }

    public static TheoryData<string> Extensions()
    {
        var data = new TheoryData<string>();
        foreach (var ext in SupportedExtensions())
            data.Add(ext);
        return data;
    }

    private static readonly string[] SettingNames = typeof(PluginConfiguration)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.DeclaringType == typeof(PluginConfiguration))
        .Select(p => p.Name)
        .ToArray();

    /// <summary>
    /// Distinct route templates on the controller, normalised the way the README writes
    /// them: leading slash, route constraints (<c>{n:int}</c>) stripped.
    /// </summary>
    private static IReadOnlyList<string> RouteTemplates() =>
        typeof(BookReaderController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>())
            .Select(a => a.Template)
            .Where(t => !string.IsNullOrEmpty(t))
            .Select(t => "/" + Regex.Replace(t!, @":\w+(?=\})", string.Empty))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>Extensions MimeTypeHelper recognises, read off its own table.</summary>
    private static IReadOnlyList<string> SupportedExtensions() =>
        Regex.Matches(
                File.ReadAllText(Path.Combine(RepoRoot, "Utils", "MimeTypeHelper.cs")),
                @"\{\s*""(\.\w+)""\s*,")
            .Select(m => m.Groups[1].Value)
            .ToList();

    /// <summary>
    /// A factory wired with the same streaming services the plugin registers. Built
    /// directly rather than through DI so the test does not need a running host.
    /// </summary>
    private static StreamingServiceFactory Factory() =>
        new(new IBookStreamingService[]
        {
            new CbzStreamingService(NullLogger<CbzStreamingService>.Instance),
            new CbrStreamingService(NullLogger<CbrStreamingService>.Instance),
            new EpubStreamingService(NullLogger<EpubStreamingService>.Instance),
            new PdfStreamingService(NullLogger<PdfStreamingService>.Instance),
        });

    private static IEnumerable<string> ConfigurationRows() =>
        TableRows(Section("## Configuration"))
            .Where(r => Cells(r).Count >= 3)
            .Where(r => !string.Equals(Cells(r)[0], "Setting", StringComparison.Ordinal));

    private static string ConfigurationRowFor(string setting) =>
        ConfigurationRows().Single(
            r => string.Equals(Normalize(Cells(r)[0]), setting, StringComparison.OrdinalIgnoreCase));

    private static string FormatRowFor(string extension) =>
        TableRows(Section("## Supported Formats"))
            .Single(r => r.Contains($"`{extension}`", StringComparison.Ordinal));

    /// <summary>
    /// Markdown table rows in a section, minus the <c>|---|</c> separators. A section may
    /// hold several tables, so header rows survive and callers filter them out.
    /// </summary>
    private static IEnumerable<string> TableRows(string section) =>
        section.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith('|') && !l.Contains("---", StringComparison.Ordinal));

    private static IReadOnlyList<string> Cells(string row) =>
        row.Trim('|').Split('|').Select(c => c.Trim()).ToList();

    private static string Normalize(string text) =>
        Regex.Replace(text, "[^a-zA-Z0-9]", string.Empty).ToLowerInvariant();

    /// <summary>Text from one <c>##</c> heading up to the next one.</summary>
    private static string Section(string heading)
    {
        var start = Readme.IndexOf(heading, StringComparison.Ordinal);
        Assert.True(start >= 0, $"README has no '{heading}' section");

        var end = Readme.IndexOf("\n## ", start + heading.Length, StringComparison.Ordinal);
        return end < 0 ? Readme[start..] : Readme[start..end];
    }

    private static string BuildYaml(string key)
    {
        var match = Regex.Match(
            File.ReadAllText(Path.Combine(RepoRoot, "build.yaml")),
            $@"^{key}:\s*""?([^""\r\n]+)""?\s*$",
            RegexOptions.Multiline);

        Assert.True(match.Success, $"build.yaml has no '{key}'");
        return match.Groups[1].Value.Trim();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "build.yaml")))
            dir = dir.Parent;

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
