using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using JellyfinBookReader.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Moq;
using Xunit;

namespace JellyfinBookReader.Tests;

/// <summary>
/// Covers the Dashboard configuration page.
///
/// The README advertised a settings page for three releases while
/// <c>Plugin.GetPages()</c> returned an empty array, so Jellyfin rendered nothing and
/// all seven settings were unreachable defaults. The failure mode is quiet in both
/// directions: a page that is declared but not embedded as a resource shows up as a
/// blank panel, and a setting the HTML forgets is simply never editable.
/// </summary>
public class ConfigurationPageTests
{
    /// <summary>Every knob an admin is supposed to be able to turn.</summary>
    private static readonly string[] SettingNames = typeof(PluginConfiguration)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.DeclaringType == typeof(PluginConfiguration))
        .Select(p => p.Name)
        .ToArray();

    //  Registration

    [Fact]
    public void GetPages_ReturnsExactlyOnePage()
    {
        Assert.Single(BuildPlugin().GetPages());
    }

    [Fact]
    public void GetPages_NamesThePageAfterThePlugin()
    {
        // Jellyfin keys the Dashboard route off Name, so it has to be stable;
        // renaming it orphans any bookmarked settings URL.
        Assert.Equal("BookReader", Page().Name);
    }

    [Fact]
    public void GetPages_PointsAtAResourceThatIsActuallyEmbedded()
    {
        // The specific quiet failure: a declared page whose resource path has a
        // typo renders an empty settings panel with no error anywhere.
        using var stream = typeof(Plugin).Assembly
            .GetManifestResourceStream(Page().EmbeddedResourcePath!);

        Assert.NotNull(stream);
    }

    [Fact]
    public void GetPages_ResourcePathIsRootedInThePluginsNamespace()
    {
        Assert.StartsWith(
            typeof(Plugin).Namespace!, Page().EmbeddedResourcePath!, StringComparison.Ordinal);
    }

    //  Page contents

    [Fact]
    public void Page_IsANonEmptyHtmlDocument()
    {
        Assert.Contains("<!DOCTYPE html>", PageHtml(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Page_IdentifiesItselfWithThePluginsGuid()
    {
        // The page loads and saves configuration through
        // ApiClient.getPluginConfiguration(pluginId); a wrong guid silently edits
        // nothing, or another plugin's settings.
        Assert.Contains(
            BuildPlugin().Id.ToString(), PageHtml(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Settings))]
    public void Page_ExposesAnInputForEverySetting(string setting)
    {
        // A setting with no input is indistinguishable, from the admin's side, from
        // a setting that does not exist.
        Assert.Matches(new Regex($@"id\s*=\s*""{setting}""", RegexOptions.IgnoreCase), PageHtml());
    }

    [Theory]
    [MemberData(nameof(Settings))]
    public void Page_LoadsEverySettingFromTheServersConfiguration(string setting)
    {
        // Rendering an input but never populating it shows the admin a blank box
        // and then writes that blank back on save.
        Assert.Contains($"config.{setting}", PageHtml(), StringComparison.Ordinal);
    }

    [Fact]
    public void Page_SavesThroughTheJellyfinApiClient()
    {
        var html = PageHtml();

        Assert.Contains("getPluginConfiguration", html, StringComparison.Ordinal);
        Assert.Contains("updatePluginConfiguration", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Page_ConstrainsNumericInputsToPositiveValues()
    {
        // Every setting is a count or a threshold; a zero page size or a zero
        // channel capacity breaks the endpoints that read them.
        var inputs = Regex.Matches(PageHtml(), @"<input[^>]*type=""number""[^>]*>");

        Assert.NotEmpty(inputs);
        Assert.All(inputs, m => Assert.Contains("min=", m.Value, StringComparison.Ordinal));
    }

    [Fact]
    public void Page_HasNoInputsForSettingsThatDoNotExist()
    {
        // A leftover input from a removed setting writes a property the server
        // discards, so the admin sees their change silently revert.
        var declared = Regex.Matches(PageHtml(), @"<input[^>]*\bid=""(\w+)""")
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal);

        Assert.All(declared, id => Assert.Contains(id, SettingNames));
    }

    //  Defaults

    [Fact]
    public void Defaults_AreAllPositive()
    {
        // These are what run until an admin opens the page, which for most
        // installations is never.
        var config = new PluginConfiguration();

        Assert.All(
            typeof(PluginConfiguration).GetProperties()
                .Where(p => p.PropertyType == typeof(int) && p.DeclaringType == typeof(PluginConfiguration)),
            p => Assert.True((int)p.GetValue(config)! > 0, $"{p.Name} default must be positive"));
    }

    [Fact]
    public void Defaults_KeepTheDefaultPageSizeWithinTheMaximum()
    {
        // The controller clamps a requested limit to MaxPageSize and falls back to
        // DefaultPageSize; a default above the maximum is immediately incoherent.
        var config = new PluginConfiguration();

        Assert.True(config.DefaultPageSize <= config.MaxPageSize);
    }

    [Fact]
    public void Defaults_WarmUpMorePagesUpFrontThanThePrefetchWindow()
    {
        // The initial warm-up covers the opening of the book; the prefetch window
        // only has to cover a single forward jump, so a larger window would mean
        // the background worker spends longer on speculative reads than on the
        // pages the reader is actually about to see.
        var config = new PluginConfiguration();

        Assert.True(config.WarmUpInitialPages >= config.WarmUpPrefetchWindow);
    }

    //  Helpers

    public static TheoryData<string> Settings()
    {
        var data = new TheoryData<string>();
        foreach (var name in SettingNames)
            data.Add(name);
        return data;
    }

    private static PluginPageInfo Page() => BuildPlugin().GetPages().Single();

    private static string PageHtml()
    {
        using var stream = typeof(Plugin).Assembly
            .GetManifestResourceStream(Page().EmbeddedResourcePath!);

        Assert.NotNull(stream);

        using var reader = new StreamReader(stream!);
        return reader.ReadToEnd();
    }

    private static Plugin BuildPlugin()
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.PluginConfigurationsPath).Returns(Path.GetTempPath());
        paths.SetupGet(p => p.PluginsPath).Returns(Path.GetTempPath());
        paths.SetupGet(p => p.ProgramDataPath).Returns(Path.GetTempPath());
        paths.SetupGet(p => p.DataPath).Returns(Path.GetTempPath());
        paths.SetupGet(p => p.CachePath).Returns(Path.GetTempPath());
        paths.SetupGet(p => p.TempDirectory).Returns(Path.GetTempPath());

        return new Plugin(paths.Object, Mock.Of<IXmlSerializer>());
    }
}
