using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using JellyfinBookReader;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Moq;
using Xunit;

namespace JellyfinBookReader.Tests;

/// <summary>
/// Guards the packaging metadata, which is spread across five files that nothing
/// else cross-checks.
///
/// Two failure modes motivate this suite, both of which have already happened here:
///
/// 1. <c>targetAbi</c> drift. The install gate is <c>targetAbi &lt;= appVersion</c>, so a
///    stale value lets a server happily *install* a plugin it then cannot load — the
///    plugin shows up as "Malfunctioned" with no hint as to why.
///
/// 2. Artifact/assembly divergence. jprm zips only what <c>artifacts</c> lists and the
///    server loads only what <c>assemblies</c> lists. When the two disagree, a
///    declared-but-unpackaged dependency fails at first use rather than at load.
/// </summary>
public class PackagingMetadataTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static readonly BuildManifest Build = BuildManifest.Load(Path.Combine(RepoRoot, "build.yaml"));

    private static readonly JsonElement Meta =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot, "meta.json"))).RootElement;

    private static readonly XDocument Csproj =
        XDocument.Load(Path.Combine(RepoRoot, "JellyfinBookReader.csproj"));

    private static readonly XDocument BuildProps =
        XDocument.Load(Path.Combine(RepoRoot, "Directory.Build.props"));

    //  Identity

    [Fact]
    public void Guid_IsIdenticalAcrossBuildYamlMetaJsonAndThePluginItself()
    {
        // A mismatch here makes the server treat an update as a different plugin,
        // so the old copy is never replaced.
        Assert.Equal(Build["guid"], Meta.GetProperty("guid").GetString());
        Assert.Equal(Guid.Parse(Build["guid"]), BuildPlugin().Id);
    }

    [Fact]
    public void Name_IsIdenticalAcrossBuildYamlMetaJsonAndThePluginItself()
    {
        Assert.Equal(Build["name"], Meta.GetProperty("name").GetString());
        Assert.Equal(Build["name"], BuildPlugin().Name);
    }

    //  Version

    [Fact]
    public void Version_IsIdenticalAcrossBuildYamlMetaJsonAndDirectoryBuildProps()
    {
        Assert.Equal(Build["version"], Meta.GetProperty("version").GetString());
        Assert.Equal(Build["version"], Property(BuildProps, "Version"));
    }

    [Theory]
    [InlineData("Version")]
    [InlineData("AssemblyVersion")]
    [InlineData("FileVersion")]
    public void Version_PropertiesAgreeWithinDirectoryBuildProps(string property)
    {
        // AssemblyVersion is what the server's assembly-load logs report, so a
        // divergence from Version makes released builds hard to identify.
        Assert.Equal(Build["version"], Property(BuildProps, property));
    }

    [Fact]
    public void Version_IsAFourPartNumber()
    {
        // jprm and the server's manifest comparison both expect four parts.
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", Build["version"]);
    }

    [Fact]
    public void Version_MajorIsAtLeastTwo()
    {
        // 2.x is the Jellyfin 12 line; 1.x builds targeted 10.11 and must not be
        // re-published under a version a 12.x server would consider an upgrade.
        Assert.True(Version.Parse(Build["version"]).Major >= 2);
    }

    //  Target ABI

    [Fact]
    public void TargetAbi_IsIdenticalInBuildYamlAndMetaJson()
    {
        Assert.Equal(Build["targetAbi"], Meta.GetProperty("targetAbi").GetString());
    }

    [Fact]
    public void TargetAbi_IsTheMajorFloorNotAPointRelease()
    {
        // The gate is `targetAbi <= appVersion`, so pinning 12.0.0.0 installs across
        // the whole 12.x line. Pinning 12.4.0.0 would lock out 12.0-12.3 for no gain.
        var abi = Version.Parse(Build["targetAbi"]);

        Assert.Equal(0, abi.Minor);
        Assert.Equal(0, abi.Build);
        Assert.Equal(0, abi.Revision);
    }

    [Fact]
    public void TargetAbi_MajorMatchesTheJellyfinPackagesCompiledAgainst()
    {
        // Compiling against a newer Jellyfin major than targetAbi declares is the
        // exact shape of the bug that made 1.2.0.1 install-but-not-load on 12.x.
        var abiMajor = Version.Parse(Build["targetAbi"]).Major;

        foreach (var package in new[] { "Jellyfin.Controller", "Jellyfin.Model" })
        {
            var version = PackageVersion(package);
            Assert.Equal(abiMajor, int.Parse(version.Split('.')[0]));
        }
    }

    [Fact]
    public void TargetAbi_MajorIsNotTheRetiredTenPrefix()
    {
        // Jellyfin dropped the "10." prefix: 10.11.11 was followed by 12.0. A
        // targetAbi of 10.x is always stale now, never a deliberate choice.
        Assert.NotEqual(10, Version.Parse(Build["targetAbi"]).Major);
    }

    //  Framework

    [Fact]
    public void Framework_MatchesTheProjectsTargetFramework()
    {
        // jprm copies the build output from bin/<config>/<framework>, so a mismatch
        // produces an empty zip rather than a build error.
        Assert.Equal(Build["framework"], Property(Csproj, "TargetFramework"));
    }

    [Fact]
    public void Framework_MatchesTheTestProjectsTargetFramework()
    {
        var tests = XDocument.Load(
            Path.Combine(RepoRoot, "JellyfinBookReader.Tests", "JellyfinBookReader.Tests.csproj"));

        Assert.Equal(Build["framework"], Property(tests, "TargetFramework"));
    }

    [Fact]
    public void Framework_MatchesThePinnedSdkMajor()
    {
        var sdk = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot, "global.json")))
            .RootElement.GetProperty("sdk").GetProperty("version").GetString()!;

        var frameworkMajor = Regex.Match(Build["framework"], @"^net(\d+)\.").Groups[1].Value;

        Assert.Equal(frameworkMajor, sdk.Split('.')[0]);
    }

    //  Artifacts vs. assemblies

    [Fact]
    public void Artifacts_AndMetaAssemblies_AreTheSameSet()
    {
        // jprm zips `artifacts`; the server loads `assemblies`. Anything in one and
        // not the other is either shipped-and-ignored or declared-and-missing.
        var assemblies = Meta.GetProperty("assemblies")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(assemblies, Build.Artifacts.ToHashSet(StringComparer.Ordinal));
    }

    [Fact]
    public void Artifacts_ContainThePluginsOwnAssembly()
    {
        var assemblyName = Property(Csproj, "AssemblyName");

        Assert.Contains($"{assemblyName}.dll", Build.Artifacts);
    }

    /// <summary>
    /// Assemblies each shipped package contributes.
    ///
    /// Spelled out rather than derived as "{packageId}.dll" because neither
    /// assumption behind that shortcut holds: PdfPig's assemblies are all named
    /// UglyToad.*, and it contributes seven of them rather than one. Getting this
    /// wrong is silent — the plugin loads and then throws FileNotFoundException the
    /// first time someone opens a PDF.
    /// </summary>
    private static readonly Dictionary<string, string[]> ShippedAssemblies = new(StringComparer.Ordinal)
    {
        ["SharpCompress"] = new[] { "SharpCompress.dll" },
        ["PdfPig"] = new[]
        {
            "UglyToad.PdfPig.dll",
            "UglyToad.PdfPig.Core.dll",
            "UglyToad.PdfPig.Fonts.dll",
            "UglyToad.PdfPig.Tokenization.dll",
            "UglyToad.PdfPig.Tokens.dll",
            "UglyToad.PdfPig.DocumentLayoutAnalysis.dll",
            "UglyToad.PdfPig.Package.dll",
        },
    };

    [Fact]
    public void Artifacts_ShipEveryPackageNotProvidedByTheServer()
    {
        // A package without ExcludeAssets=runtime has no copy on the server, so it
        // must travel in the zip. SharpCompress was declared in `assemblies` but
        // absent from `artifacts` for three releases; CBR support only worked
        // because it silently bound to the server's copy.
        foreach (var package in ShippedPackages())
        {
            Assert.True(
                ShippedAssemblies.ContainsKey(package),
                $"{package} is shipped but has no entry in ShippedAssemblies");

            foreach (var assembly in ShippedAssemblies[package])
            {
                Assert.Contains(assembly, Build.Artifacts);
            }
        }
    }

    [Fact]
    public void Artifacts_ShipEveryAssemblyTheBuildActuallyProduces()
    {
        // Catches the reverse of the above: a package that quietly grows a new
        // assembly in a version bump. Compares against the real build output rather
        // than the hand-written map, so the map cannot drift unnoticed.
        var outputDir = Path.Combine(RepoRoot, "bin", "Debug", Build["framework"]);
        if (!Directory.Exists(outputDir))
            return; // nothing built yet; the other tests still gate the metadata

        var serverProvided = ServerProvidedPackages();

        var produced = Directory.EnumerateFiles(outputDir, "*.dll")
            .Select(Path.GetFileName)
            .Where(name => ShippedAssemblies.Values.Any(group =>
                group.Any(a => a.Split('.')[0] == name!.Split('.')[0])))
            .Where(name => !serverProvided.Any(p => name!.StartsWith(p, StringComparison.Ordinal)));

        foreach (var assembly in produced)
        {
            Assert.Contains(assembly!, Build.Artifacts);
        }
    }

    [Fact]
    public void Artifacts_DoNotShipServerProvidedPackages()
    {
        // Shipping a second copy of a server assembly risks loading a different
        // version than the server's own, which fails in confusing ways at runtime.
        foreach (var package in ServerProvidedPackages())
        {
            Assert.DoesNotContain($"{package}.dll", Build.Artifacts);
        }
    }

    [Fact]
    public void Artifacts_HaveNoDuplicates()
    {
        Assert.Equal(Build.Artifacts.Count, Build.Artifacts.Distinct(StringComparer.Ordinal).Count());
    }

    //  Dependency pinning

    [Fact]
    public void ServerProvidedPackages_AreMarkedExcludeAssetsRuntime()
    {
        // The inverse of the check above, stated as an allow-list: if a new
        // Microsoft.* or Jellyfin.* reference appears without the marker, it will
        // be shipped by default and shadow the server's copy.
        var shipped = ShippedPackages();

        Assert.DoesNotContain(shipped, p =>
            p.StartsWith("Jellyfin.", StringComparison.Ordinal) ||
            p.StartsWith("Microsoft.", StringComparison.Ordinal) ||
            p.StartsWith("System.", StringComparison.Ordinal));
    }

    [Fact]
    public void MicrosoftDataSqlite_IsPinnedToTheServersMajor()
    {
        // The plugin binds to the server's copy at load time; compiling against a
        // newer major than the server ships fails to load outright. Jellyfin 12.x
        // ships 10.0.x.
        Assert.StartsWith("10.0.", PackageVersion("Microsoft.Data.Sqlite"), StringComparison.Ordinal);
    }

    [Fact]
    public void TestProject_CarriesRuntimeCopiesOfTheServerProvidedPackages()
    {
        // There is no server under `dotnet test`, so the test host must bring its
        // own copies — none of these may carry ExcludeAssets=runtime.
        var tests = XDocument.Load(
            Path.Combine(RepoRoot, "JellyfinBookReader.Tests", "JellyfinBookReader.Tests.csproj"));

        foreach (var package in ServerProvidedPackages())
        {
            var reference = PackageReferences(tests)
                .SingleOrDefault(r => (string?)r.Attribute("Include") == package);

            Assert.NotNull(reference);
            Assert.Null(ExcludeAssets(reference!));
        }
    }

    [Theory]
    [InlineData("Jellyfin.Controller")]
    [InlineData("Jellyfin.Model")]
    [InlineData("Microsoft.Data.Sqlite")]
    public void TestProject_PinsServerProvidedPackagesToTheSameVersionAsThePlugin(string package)
    {
        // Testing against a different version than the plugin compiles against
        // means the suite can pass on APIs the shipped build does not have.
        var tests = XDocument.Load(
            Path.Combine(RepoRoot, "JellyfinBookReader.Tests", "JellyfinBookReader.Tests.csproj"));

        Assert.Equal(PackageVersion(package), PackageVersion(tests, package));
    }

    //  Helpers

    private static Plugin BuildPlugin()
    {
        // The constructor composes its config and data paths eagerly, so the string
        // path properties are all stubbed. Reading Id and Name off a real instance
        // beats grepping Plugin.cs, which would still pass if the override were gone.
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.PluginConfigurationsPath).Returns(Path.GetTempPath());
        paths.SetupGet(p => p.PluginsPath).Returns(Path.GetTempPath());
        paths.SetupGet(p => p.ProgramDataPath).Returns(Path.GetTempPath());
        paths.SetupGet(p => p.DataPath).Returns(Path.GetTempPath());
        paths.SetupGet(p => p.CachePath).Returns(Path.GetTempPath());
        paths.SetupGet(p => p.TempDirectory).Returns(Path.GetTempPath());

        return new Plugin(paths.Object, Mock.Of<IXmlSerializer>());
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "build.yaml")))
            dir = dir.Parent;

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string Property(XDocument project, string name) =>
        project.Descendants(name).Single().Value.Trim();

    private static IEnumerable<XElement> PackageReferences(XDocument project) =>
        project.Descendants("PackageReference");

    private static string? ExcludeAssets(XElement reference) =>
        (string?)reference.Attribute("ExcludeAssets") ?? reference.Elements("ExcludeAssets").SingleOrDefault()?.Value;

    private static string? PrivateAssets(XElement reference) =>
        (string?)reference.Attribute("PrivateAssets") ?? reference.Elements("PrivateAssets").SingleOrDefault()?.Value;

    /// <summary>
    /// Analyzers, which run during compilation and are never part of the plugin.
    /// They are kept out of the output by PrivateAssets="All" rather than by
    /// ExcludeAssets=runtime, so they are neither shipped nor server-provided.
    /// </summary>
    private static bool IsBuildTimeOnly(XElement reference) =>
        string.Equals(PrivateAssets(reference), "All", StringComparison.OrdinalIgnoreCase);

    private static string PackageVersion(string package) => PackageVersion(Csproj, package);

    private static string PackageVersion(XDocument project, string package) =>
        ResolveProperties(
            project,
            (string)PackageReferences(project)
                .Single(r => (string?)r.Attribute("Include") == package)
                .Attribute("Version")!);

    /// <summary>
    /// Substitutes <c>$(Name)</c> references with the default the project declares for
    /// them. The Jellyfin version is held in a property so CI can recompile against a
    /// later 12.x line; every assertion here is about what a *shipped* build pins, which
    /// is that default.
    /// </summary>
    private static string ResolveProperties(XDocument project, string value) =>
        Regex.Replace(value, @"\$\((\w+)\)", match =>
        {
            var property = project.Descendants()
                .Where(e => e.Name.LocalName == "PropertyGroup")
                .Elements()
                .LastOrDefault(e => e.Name.LocalName == match.Groups[1].Value);

            Assert.True(property != null, $"csproj references $({match.Groups[1].Value}) but never defines it");
            return property!.Value;
        });

    /// <summary>Packages with no server-provided copy, which must travel in the zip.</summary>
    private static List<string> ShippedPackages() =>
        PackageReferences(Csproj)
            .Where(r => !IsBuildTimeOnly(r))
            .Where(r => !string.Equals(ExcludeAssets(r), "runtime", StringComparison.OrdinalIgnoreCase))
            .Select(r => (string)r.Attribute("Include")!)
            .ToList();

    /// <summary>Packages the server supplies at load time, compiled against but not shipped.</summary>
    private static List<string> ServerProvidedPackages() =>
        PackageReferences(Csproj)
            .Where(r => string.Equals(ExcludeAssets(r), "runtime", StringComparison.OrdinalIgnoreCase))
            .Select(r => (string)r.Attribute("Include")!)
            .ToList();
}

/// <summary>
/// A deliberately minimal reader for the handful of top-level scalars and the single
/// list that build.yaml contains. Taking a YAML dependency for this would mean
/// shipping a parser the plugin itself never uses.
/// </summary>
internal sealed class BuildManifest
{
    private readonly Dictionary<string, string> _scalars;

    private BuildManifest(Dictionary<string, string> scalars, IReadOnlyList<string> artifacts)
    {
        _scalars = scalars;
        Artifacts = artifacts;
    }

    public IReadOnlyList<string> Artifacts { get; }

    public string this[string key] => _scalars[key];

    public static BuildManifest Load(string path)
    {
        var scalars = new Dictionary<string, string>(StringComparer.Ordinal);
        var artifacts = new List<string>();
        var inArtifacts = false;

        foreach (var raw in File.ReadLines(path))
        {
            var listItem = Regex.Match(raw, @"^\s+-\s*""?([^""]+)""?\s*$");
            if (inArtifacts && listItem.Success)
            {
                artifacts.Add(listItem.Groups[1].Value);
                continue;
            }

            var scalar = Regex.Match(raw, @"^([A-Za-z]\w*):\s*(.*)$");
            if (!scalar.Success)
                continue;

            inArtifacts = scalar.Groups[1].Value == "artifacts";

            var value = scalar.Groups[2].Value.Trim().Trim('"');
            if (value.Length > 0 && value != ">" && value != "|-")
                scalars[scalar.Groups[1].Value] = value;
        }

        return new BuildManifest(scalars, artifacts);
    }
}
