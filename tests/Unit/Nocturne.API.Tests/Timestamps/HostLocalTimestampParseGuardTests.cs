using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Timestamps;

/// <summary>
/// A <c>DateTime</c>/<c>DateTimeOffset</c> parse that passes no
/// <see cref="System.Globalization.DateTimeStyles"/>, or passes <c>DateTimeStyles.None</c>, reads a
/// zone-less string as the API host's local time and converts an explicit offset into it, so the
/// stored instant moves with the container's time zone. Parsing with <c>RoundtripKind</c> and then
/// relabelling the result UTC with <c>SpecifyKind</c> shifts an offset string the same way, since
/// the offset was already folded into host-local time. Timestamps go through
/// <see cref="UploaderTimestamp"/> instead.
/// </summary>
/// <remarks>
/// A scan of the bound sources, which compile once with the rest of <c>src</c>: a call is a parse when the model binds it to <c>Parse</c>, <c>TryParse</c>,
/// <c>ParseExact</c> or <c>TryParseExact</c> of <c>DateTime</c> or <c>DateTimeOffset</c>, whatever the spelling of the type. The
/// CI runner is on UTC, where host-local and UTC agree, so no behavioural test
/// can catch a new call site there.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class HostLocalTimestampParseGuardTests
{
    private static readonly string[] ScannedTrees = ["src/API", "src/Core", "src/Connectors"];

    private static readonly AllowedSite[] Allowed =
    [
        new("src/API/Nocturne.API/Controllers/V1/EntriesController.cs", "IfModifiedSince",
            "an HTTP-date always names GMT, so the host zone never applies"),
        new("src/API/Nocturne.API/Controllers/V1/ProfileController.cs", "IfModifiedSince",
            "an HTTP-date always names GMT, so the host zone never applies"),
    ];

    private const string StylesType = "System.Globalization.DateTimeStyles";

    private static readonly HashSet<string> ParseMethods = ["Parse", "TryParse", "ParseExact", "TryParseExact"];

    private static readonly Lazy<Scanned> Scanning = new(Scan);

    private static IReadOnlyList<ParseSite> Sites => Scanning.Value.Sites;

    [Fact]
    public void NoTimestampIsParsedInHostLocalTime()
    {
        var offenders = Sites
            .Where(site => !Allowed.Any(allowed => allowed.Covers(site)))
            .Select(site => site.ToString())
            .ToList();

        Scanning.Value.Unbound.Should().BeEmpty("a parse the scan cannot bind proves nothing about its styles");
        offenders.Should().BeEmpty(
            "these parses read a timestamp in the host's time zone; " +
            "use UploaderTimestamp.TryParse or ParseUtcDateTime, or allowlist the site with a reason");
    }

    [Fact]
    public void EveryAllowlistEntryStillMatchesASite()
    {
        Allowed.Where(allowed => !Sites.Any(allowed.Covers))
            .Should().BeEmpty("a stale entry would silently cover a future call in that file");
    }

    [Theory]
    [InlineData("DateTime.Parse(s)", "no DateTimeStyles")]
    [InlineData("DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, out var r)", "no DateTimeStyles")]
    [InlineData("DateTime.ParseExact(s, \"O\", CultureInfo.InvariantCulture)", "no DateTimeStyles")]
    [InlineData("DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var r)", "DateTimeStyles.None")]
    [InlineData("DateTimeOffset.ParseExact(s, \"O\", null, System.Globalization.DateTimeStyles.None)", "DateTimeStyles.None")]
    [InlineData("DateTime.TryParse(s, null, DateTimeStyles.RoundtripKind, out var r) ? DateTime.SpecifyKind(r, DateTimeKind.Utc) : default",
        "RoundtripKind relabelled UTC by SpecifyKind")]
    [InlineData("DateTime.TryParse(s, null, DateTimeStyles.RoundtripKind, out var r) ? r : default", null)]
    [InlineData("DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var r)", null)]
    [InlineData("DateTime.TryParseExact(s, \"O\", null, DateTimeStyles.AdjustToUniversal, out var r)", null)]
    [InlineData("System.DateTime.Parse(s)", "no DateTimeStyles")]
    [InlineData("global::System.DateTimeOffset.Parse(s)", "no DateTimeStyles")]
    [InlineData("Dt.Parse(s)", "no DateTimeStyles")]
    [InlineData("Dt.TryParse(s, null, (DateTimeStyles)0, out var r)", "DateTimeStyles.None")]
    [InlineData("Dt.TryParse(s, null, NoStyle, out var r)", "DateTimeStyles.None")]
    [InlineData("Dt.TryParse(s, null, RoundTrip, out var r) ? Dt.SpecifyKind(r, DateTimeKind.Utc) : default", "RoundtripKind relabelled UTC by SpecifyKind")]
    [InlineData("Dt.TryParse(s, null, DateTimeStyles.RoundtripKind, out var r) ? Dt.SpecifyKind(r, (DateTimeKind)1) : default", "RoundtripKind relabelled UTC by SpecifyKind")]
    [InlineData("Dt.TryParse(s, null, DateTimeStyles.RoundtripKind, out var r) ? Dt.SpecifyKind(r, DateTimeKind.Local) : default", null)]
    [InlineData("Other.Parse(s)", null)]
    public void DetectsHostLocalParseShapes(string expression, string? expectedReason)
    {
        var source = "using System.Globalization;\nusing Dt = System.DateTime;\n"
            + $"class Other {{ public static object Parse(string s) => s; }}\n"
            + $"class C {{ const DateTimeStyles NoStyle = DateTimeStyles.None; const DateTimeStyles RoundTrip = DateTimeStyles.RoundtripKind; object M(string s) => {expression}; }}";

        var scan = Detect(source);

        scan.Unbound.Should().BeEmpty();
        scan.Sites.Select(site => site.Reason).Should().BeEquivalentTo(expectedReason is null ? [] : new[] { expectedReason });
        MayHold(source).Should().BeTrue("the scan does not parse a file this filter turns away");
    }

    [Fact]
    public void AStaticImportOfDateTimeIsSeen()
    {
        var scan = Detect("using static System.DateTime;\nclass C { object M(string s) => Parse(s); }");

        scan.Unbound.Should().BeEmpty();
        scan.Sites.Select(site => site.Reason).Should().Equal("no DateTimeStyles");
    }

    [Theory]
    [InlineData("Missing.Parse(s)")]
    [InlineData("Missing?.Parse(s)")]
    [InlineData("Missing.Parse<int>(s)")]
    [InlineData("Missing?.Parse<int>(s)")]
    [InlineData("TryParse<int>(s)")]
    [InlineData("missing.TryParseExact(s, \"O\", null, default, out var r)")]
    public void AParseTheScanCannotBindIsReported(string call) =>
        Detect($"class C {{ object? M(string s, Missing missing) => {call}; }}").Unbound.Should().NotBeEmpty();

    /// <summary>
    /// Whether <paramref name="text"/> can hold a site: a site names a date type and a parse method, however the
    /// type is aliased. The scan binds only the files this admits.
    /// </summary>
    private static bool MayHold(string text) =>
        text.Contains("DateTime", StringComparison.Ordinal) && text.Contains("Parse", StringComparison.Ordinal);

    private sealed record Scanned(IReadOnlyList<ParseSite> Sites, IReadOnlyList<string> Unbound);

    private static Scanned Detect(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source);
        return Detect(compilation, RepoCompilation.SnippetTree(compilation), "C.cs");
    }

    private static Scanned Detect(CSharpCompilation compilation, SyntaxTree syntax, string path)
    {
        var model = compilation.GetSemanticModel(syntax);
        var sites = new List<ParseSite>();
        var unbound = new List<string>();

        foreach (var call in syntax.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var line = syntax.GetLineSpan(call.Span).StartLinePosition.Line + 1;
            if (model.Bound(call) is not IMethodSymbol method)
            {
                if (ParseMethods.Contains(NameOf(call.Expression)))
                    unbound.Add($"{path}:{line}: {call}");
                continue;
            }

            if (HostLocalReason(model, call, method) is { } reason)
                sites.Add(new ParseSite(path, line, call.ArgumentList.Arguments[0].ToString(), reason));
        }

        return new Scanned(sites, unbound);
    }

    private static Scanned Scan()
    {
        var sites = new List<ParseSite>();
        var unbound = new List<string>();

        var compilation = RepoCompilation.Under("src");

        foreach (var source in ScannedTrees.SelectMany(RepoSources.Under).Where(source => MayHold(source.Text)))
        {
            var scan = Detect(compilation, source.Tree, source.Path);
            sites.AddRange(scan.Sites);
            unbound.AddRange(scan.Unbound);
        }

        return new Scanned(sites, unbound);
    }

    private static string NameOf(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => "",
    };

    private static string? HostLocalReason(SemanticModel model, InvocationExpressionSyntax call, IMethodSymbol method)
    {
        if (!ParseMethods.Contains(method.Name) || method.ContainingType.ToDisplayString() is not ("System.DateTime" or "System.DateTimeOffset"))
            return null;

        var styles = method.Parameters.FirstOrDefault(parameter => parameter.Type.ToDisplayString() == StylesType);
        if (styles is null)
            return "no DateTimeStyles";

        var argument = call.ArgumentList.Arguments.FirstOrDefault(argument =>
            SymbolEqualityComparer.Default.Equals(ParameterOf(model, argument), styles));
        if (argument is null || model.GetConstantValue(argument.Expression) is not { HasValue: true } constant)
            return null;

        var value = Convert.ToInt32(constant.Value);
        if (value == 0)
            return "DateTimeStyles.None";

        return (value & (int)System.Globalization.DateTimeStyles.RoundtripKind) != 0 && IsRelabelledUtc(model, call, method)
            ? "RoundtripKind relabelled UTC by SpecifyKind"
            : null;
    }

    private static IParameterSymbol? ParameterOf(SemanticModel model, ArgumentSyntax argument)
    {
        if (argument.NameColon is { } named)
            return (model.GetSymbolInfo(named.Name).Symbol as IParameterSymbol);

        var call = (InvocationExpressionSyntax)argument.Parent!.Parent!;
        var method = (IMethodSymbol)model.GetSymbolInfo(call).Symbol!;
        var index = call.ArgumentList.Arguments.IndexOf(argument);
        return index < method.Parameters.Length ? method.Parameters[index] : null;
    }

    /// <summary>
    /// Whether the enclosing member hands the parsed value (the <c>out</c> variable, or the local the
    /// result is assigned to) to <c>DateTime.SpecifyKind(..., DateTimeKind.Utc)</c>.
    /// </summary>
    private static bool IsRelabelledUtc(SemanticModel model, InvocationExpressionSyntax call, IMethodSymbol method)
    {
        var parsed = method.Name.StartsWith("Try", StringComparison.Ordinal)
            ? OutVariable(model, call.ArgumentList.Arguments.Last())
            : call.Ancestors().OfType<VariableDeclaratorSyntax>().Select(declarator => model.GetDeclaredSymbol(declarator)).FirstOrDefault();
        var scope = call.Ancestors().FirstOrDefault(node =>
            node is MemberDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax);
        if (parsed is null || scope is null)
            return false;

        return scope.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(relabel =>
            model.Bound(relabel).IsMember("System.DateTime", "SpecifyKind")
            && relabel.ArgumentList.Arguments.Count == 2
            && model.GetConstantValue(relabel.ArgumentList.Arguments[1].Expression) is { HasValue: true, Value: (int)DateTimeKind.Utc }
            && relabel.ArgumentList.Arguments[0].Expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                .Any(name => SymbolEqualityComparer.Default.Equals(model.Bound(name), parsed)));
    }

    private static ISymbol? OutVariable(SemanticModel model, ArgumentSyntax argument) => argument.Expression switch
    {
        DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax single } => model.GetDeclaredSymbol(single),
        IdentifierNameSyntax name => model.Bound(name),
        _ => null,
    };

    private sealed record ParseSite(string Path, int Line, string FirstArgument, string Reason)
    {
        public override string ToString() => $"{Path}:{Line} ({FirstArgument}): {Reason}";
    }

    private sealed record AllowedSite(string Path, string ArgumentContains, string Reason)
    {
        public bool Covers(ParseSite site) =>
            site.Path == Path && site.FirstArgument.Contains(ArgumentContains, StringComparison.Ordinal);
    }
}
