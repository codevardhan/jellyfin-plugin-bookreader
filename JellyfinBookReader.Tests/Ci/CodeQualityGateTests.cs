using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace JellyfinBookReader.Tests.Ci;

/// <summary>
/// Assertions over the static-analysis configuration itself.
///
/// The analyzer set is only worth having while it is still enforcing. Each of the
/// properties below can be switched off by a single line in the csproj to make a
/// build go green, and nothing else in the suite would notice — the plugin would
/// keep compiling and every other test would keep passing. These tests make that
/// switch-off visible.
///
/// They assert configuration rather than behaviour on purpose: there is no way to
/// observe "CA1849 is an error" from inside a test run, because the compile that
/// would have failed is the one that produced the test assembly.
/// </summary>
public class CodeQualityGateTests
{
    private static readonly string Root = RepoRoot();

    private static readonly XDocument Csproj =
        XDocument.Load(Path.Combine(Root, "JellyfinBookReader.csproj"));

    // Analyzers

    [Theory]
    [InlineData("SerilogAnalyzer")]
    [InlineData("StyleCop.Analyzers")]
    [InlineData("SmartAnalyzers.MultithreadingAnalyzer")]
    public void Csproj_ReferencesTheOfficialAnalyzer(string package)
    {
        // The set every official Jellyfin plugin uses. Adopting it is what surfaced
        // the twelve synchronous zip reads that were blocking thread-pool threads on
        // every comic page request.
        Assert.Contains(package, PackageIds(), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("SerilogAnalyzer")]
    [InlineData("StyleCop.Analyzers")]
    [InlineData("SmartAnalyzers.MultithreadingAnalyzer")]
    public void Analyzer_IsBuildTimeOnlyAndNeverShipped(string package)
    {
        // Without PrivateAssets="All" an analyzer becomes a declared dependency of
        // the plugin and lands in the output directory, which jprm would then zip
        // into the release as if it were a runtime dependency.
        Assert.Equal("All", Assets(package, "PrivateAssets"), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Analyzers_AreNotListedAsShippedAssemblies()
    {
        // The paired assertion to the one above, read from the packaging side: an
        // analyzer must never appear in build.yaml's artifacts list.
        var artifacts = File.ReadAllText(Path.Combine(Root, "build.yaml"));

        Assert.DoesNotContain("StyleCop", artifacts, StringComparison.Ordinal);
        Assert.DoesNotContain("Analyzer", artifacts, StringComparison.Ordinal);
    }

    // Enforcement

    [Fact]
    public void Csproj_TreatsWarningsAsErrors()
    {
        // This is the line that makes every rule below actually gate. The plugin was
        // brought to zero warnings before it was enabled, so it holds today; the
        // point of the test is that it keeps holding.
        Assert.Equal("true", Property("TreatWarningsAsErrors"), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Csproj_EnablesTheFullAnalysisRuleSet()
    {
        // The default mode runs a small subset. AllEnabledByDefault is what turned up
        // CA2100 on the migration SQL and CA1826 on the item-lookup fallback.
        Assert.Equal("AllEnabledByDefault", Property("AnalysisMode"), StringComparer.Ordinal);
    }

    [Fact]
    public void Csproj_KeepsNullableReferenceTypesEnabled()
    {
        Assert.Equal("enable", Property("Nullable"), StringComparer.OrdinalIgnoreCase);
    }

    // Rule severities

    [Fact]
    public void Repository_HasAnEditorConfig()
    {
        // Severities live here, not in a ruleset file: Jellyfin's plugin template
        // dropped jellyfin.ruleset in favour of .editorconfig.
        Assert.True(File.Exists(Path.Combine(Root, ".editorconfig")));
    }

    [Theory]
    [InlineData("CA1849")] // Call async methods when in an async method
    [InlineData("CA1305")] // Specify IFormatProvider
    [InlineData("CA1725")] // Parameter names should match base declaration
    public void EditorConfig_EnforcesARuleThatFoundARealDefect(string rule)
    {
        // Each of these flagged something genuine in the plugin: CA1849 the twelve
        // synchronous zip reads on async request paths, CA1305 culture-sensitive
        // numeric conversion in the DB migration, CA1725 three parameter names that
        // had drifted from the interface they implement.
        //
        // Scoped to the plugin's own severities, because two of the three are
        // deliberately switched off for test code further down the file, where the
        // trade-offs differ. Asserting "not suppressed anywhere" would conflate the
        // two and fail for the wrong reason.
        Assert.Contains(
            $"dotnet_diagnostic.{rule}.severity = error",
            PluginSeverities(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void EditorConfig_DocumentsEveryPluginSpecificSuppression()
    {
        // The official template's severities are taken as given. Anything this
        // repository switches off beyond them is a judgement call, and a bare
        // `severity = none` with no reason is indistinguishable from an oversight.
        var lines = EditorConfig().Split('\n');

        var localSection = lines
            .SkipWhile(l => !l.Contains("Plugin-specific additions", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(localSection);

        var suppressed = localSection
            .Select((line, index) => (line: line.Trim(), index))
            .Where(x => x.line.EndsWith("severity = none", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(suppressed);

        foreach (var (line, index) in suppressed)
        {
            // A justification is the nearest comment above the rule, so walk back
            // past any adjacent rules in the same group to find it.
            var hasComment = localSection
                .Take(index)
                .Reverse()
                .TakeWhile(l => l.Trim().Length > 0)
                .Any(l => l.TrimStart().StartsWith('#'));

            Assert.True(hasComment, $"{line} is suppressed with no stated reason");
        }
    }

    // Helpers

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "build.yaml")))
            dir = dir.Parent;
        return dir!.FullName;
    }

    private static string EditorConfig() =>
        File.ReadAllText(Path.Combine(Root, ".editorconfig"));

    /// <summary>
    /// The part of .editorconfig that applies to the plugin, i.e. everything before
    /// the first test-only section. Severities set after that point govern test code
    /// and say nothing about what the shipped assembly is held to.
    /// </summary>
    private static string PluginSeverities()
    {
        var text = EditorConfig();
        var firstTestSection = text.IndexOf("[tests/", StringComparison.Ordinal);

        Assert.True(firstTestSection > 0, "expected a test-scoped section in .editorconfig");

        return text[..firstTestSection];
    }

    private static string Property(string name) =>
        Csproj.Descendants(name).Single().Value.Trim();

    private static string[] PackageIds() =>
        Csproj.Descendants("PackageReference")
            .Select(r => (string?)r.Attribute("Include") ?? string.Empty)
            .ToArray();

    private static string? Assets(string package, string name)
    {
        var reference = Csproj.Descendants("PackageReference")
            .Single(r => (string?)r.Attribute("Include") == package);

        return (string?)reference.Attribute(name)
            ?? reference.Elements(name).SingleOrDefault()?.Value;
    }
}
