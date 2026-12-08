using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using JellyfinBookReader.Api;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace JellyfinBookReader.Tests.Api;

/// <summary>
/// Holds <c>[ProducesResponseType]</c> to what the controller actually does.
///
/// These attributes are the only machine-readable description of the API — they are what
/// Jellyfin's Swagger UI renders and what a generated client switches on. Nothing about
/// a wrong one is visible at runtime: the endpoint still returns the right status, the
/// documentation just lies about it, and a generated client has no branch for a code it
/// was never told existed.
///
/// Reflection can see the attributes but not the method bodies, so the status codes an
/// endpoint can actually return are read from the controller's source. That is the only
/// way to check the two interesting directions — a returned code that is undeclared, and
/// a declared code that is unreachable.
/// </summary>
public class ProducesResponseTypeTests
{
    /// <summary>
    /// Maps the <c>ControllerBase</c> helpers the controller uses onto the status code
    /// each one produces. <c>File</c> and <c>Ok</c> both mean 200.
    /// </summary>
    private static readonly Dictionary<string, int> HelperStatusCodes = new(StringComparer.Ordinal)
    {
        ["Ok"] = 200,
        ["File"] = 200,
        ["BadRequest"] = 400,
        ["NotFound"] = 404,
        ["Conflict"] = 409,
        ["UnprocessableEntity"] = 422,
    };

    private static readonly string ControllerSource = File.ReadAllText(
        Path.Combine(FindRepoRoot(), "Api", "BookReaderController.cs"));

    [Fact]
    public void EveryEndpointIsAnnotated()
    {
        // A new endpoint shipping with no attributes at all is the easy failure, and
        // the one nothing else in the suite would notice.
        Assert.All(Actions(), a => Assert.NotEmpty(Declared(a)));
    }

    [Fact]
    public void ThereAreEndpointsToCheck()
    {
        // Guards every other test here: if the reflection query stops matching, they
        // would all pass over an empty collection.
        Assert.Equal(RouteCount(), Actions().Count);
        Assert.True(Actions().Count >= 20, "expected at least 20 annotated endpoints");
    }

    [Theory]
    [MemberData(nameof(ActionNames))]
    public void EveryEndpointDeclaresASuccessCode(string action)
    {
        // An endpoint documented only by its failure modes tells a client nothing about
        // the shape of the response it is being written against.
        Assert.Contains(Declared(Action(action)), c => c is >= 200 and < 300);
    }

    [Theory]
    [MemberData(nameof(ActionNames))]
    public void EveryStatusCodeAnEndpointReturnsIsDeclared(string action)
    {
        var returned = Returned(Action(action));
        var declared = Declared(Action(action));

        Assert.All(
            returned,
            code => Assert.True(
                declared.Contains(code),
                $"{action} can return {code} but does not declare it"));
    }

    [Theory]
    [MemberData(nameof(ActionNames))]
    public void EveryDeclaredStatusCodeIsReachable(string action)
    {
        // The reverse drift, and the quieter one: a code copy-pasted from a neighbouring
        // endpoint documents a branch that does not exist, so a client writes handling
        // for a response it will never see.
        var returned = Returned(Action(action));
        var declared = Declared(Action(action));

        Assert.All(
            declared,
            code => Assert.True(
                returned.Contains(code),
                $"{action} declares {code} but never returns it"));
    }

    //  Helpers

    public static TheoryData<string> ActionNames()
    {
        var data = new TheoryData<string>();
        foreach (var action in Actions())
            data.Add(action.Name);
        return data;
    }

    /// <summary>Public action methods declared on the controller itself.</summary>
    private static IReadOnlyList<MethodInfo> Actions() =>
        typeof(BookReaderController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any())
            .ToList();

    private static MethodInfo Action(string name) =>
        Actions().Single(m => string.Equals(m.Name, name, StringComparison.Ordinal));

    private static IReadOnlyCollection<int> Declared(MethodInfo action) =>
        action.GetCustomAttributes<ProducesResponseTypeAttribute>()
            .Select(a => a.StatusCode)
            .ToHashSet();

    /// <summary>
    /// Every status code the endpoint can actually produce: the ones its own body
    /// returns, plus the automatic 400 that <c>[ApiController]</c> emits when a
    /// <c>[FromBody]</c> payload fails model binding, which happens before the action
    /// runs and so never appears in its source.
    /// </summary>
    private static IReadOnlyCollection<int> Returned(MethodInfo action)
    {
        var body = MethodBody(action.Name);
        var codes = new HashSet<int>();

        if (action.GetParameters().Any(p => p.GetCustomAttribute<FromBodyAttribute>() != null))
            codes.Add(400);

        foreach (var match in Regex.Matches(body, @"\breturn\s+(\w+)\s*\(").Cast<Match>())
        {
            if (HelperStatusCodes.TryGetValue(match.Groups[1].Value, out var code))
                codes.Add(code);
        }

        // StatusCode(StatusCodes.StatusNNN...) — used where no named helper exists.
        foreach (var match in Regex.Matches(body, @"StatusCode\(\s*StatusCodes\.Status(\d{3})").Cast<Match>())
            codes.Add(int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));

        Assert.True(codes.Count > 0, $"could not read any status code out of {action.Name}'s body");
        return codes;
    }

    /// <summary>
    /// The source text of one action's body. String literals are blanked first so that
    /// braces inside them — interpolation holes, mostly — cannot unbalance the match.
    /// </summary>
    private static string MethodBody(string action)
    {
        var source = Regex.Replace(ControllerSource, @"""(?:[^""\\\n]|\\.)*""", @"""""");

        var signature = Regex.Match(source, $@"\bpublic\b[^\n;]*?\b{action}\s*\(");
        Assert.True(signature.Success, $"no method named {action} in the controller source");

        var open = source.IndexOf('{', signature.Index + signature.Length);
        Assert.True(open > 0, $"no body found for {action}");

        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0)
                return source[open..(i + 1)];
        }

        throw new InvalidOperationException($"unbalanced braces reading {action}");
    }

    /// <summary>Distinct HTTP method attributes across the controller, as a cross-check.</summary>
    private static int RouteCount() =>
        typeof(BookReaderController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Count(m => m.GetCustomAttributes<HttpMethodAttribute>().Any());

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "build.yaml")))
            dir = dir.Parent;

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
