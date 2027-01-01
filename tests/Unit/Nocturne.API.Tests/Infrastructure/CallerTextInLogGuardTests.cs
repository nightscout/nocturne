using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Extensions.Logging;
using Nocturne.API.Helpers;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A text that a request passes to an action or a hub method is logged only through
/// <see cref="LogText"/> or <see cref="FoldedText"/>, also where the action hands it on to a service:
/// a line break in it would forge a log line.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class CallerTextInLogGuardTests
{
    /// <summary>What runs in the API's process.</summary>
    private static readonly string[] Sources = ["src/API", "src/Core", "src/Infrastructure", "src/Connectors"];

    private const string Support = """
        global using Microsoft.AspNetCore.Mvc;
        global using Microsoft.AspNetCore.SignalR;
        global using Nocturne.API.Helpers;
        global using Nocturne.Core.Models;

        interface IStore { void Keep(string id); string NameOf(string id); }
        class Store(ILogger log) : IStore
        {
            public void Keep(string key) => log.LogDebug("{Key}", key);
            public string NameOf(string id) => "";
        }
        abstract class Reader { public abstract void Read(string id); }
        class LoggingReader(ILogger log) : Reader { public override void Read(string key) => log.LogDebug("{Key}", key); }
        """;

    [Fact]
    public void No_log_call_writes_the_text_of_a_request_as_it_was_sent()
    {
        var text = new CallerText(RepoCompilation.Under("src"), Sources.SelectMany(RepoSources.Under).Select(file => file.Tree));

        text.Unbound.Should().BeEmpty("the guard cannot judge a log call that it cannot bind");
        text.LoggedRaw().Should().BeEmpty($"the caller wrote this text; log it with {nameof(LogText)}.{nameof(LogText.Sanitize)}");
    }

    [Theory]
    [InlineData("log.LogInformation(\"{Id}\", id);", 1)]
    [InlineData("log.LogWarning(new Exception(), \"{A} {B}\", 1, id);", 1)]
    [InlineData("log.LogInformation($\"{id}\");", 1)]
    [InlineData("log.LogInformation(\"a\" + id);", 1)]
    [InlineData("log.LogInformation(\"{Id}\", id ?? \"none\");", 1)]
    [InlineData("log.LogInformation(\"{Id}\", id.Length > 3 ? id : \"short\");", 1)]
    [InlineData("log.LogInformation(\"{Id}\", id.Trim());", 1)]
    [InlineData("log.LogInformation(\"{Id}\", id?.Trim());", 1)]
    [InlineData("log.LogInformation(\"{Id}\", Uri.UnescapeDataString(id));", 1)]
    [InlineData("log.LogInformation(\"{Id}\", new object[] { id });", 1)]
    [InlineData("using var scope = log.BeginScope(\"{Id}\", id);", 1)]
    [InlineData("LoggerExtensions.LogDebug(log, \"{Id}\", id);", 1)]
    [InlineData("var copy = id; log.LogDebug(\"{Id}\", copy);", 1)]
    [InlineData("string copy; copy = id; log.LogDebug(\"{Id}\", copy);", 1)]
    [InlineData("void Write(string it) => log.LogDebug(\"{Id}\", it); Write(id);", 1)]
    [InlineData("store.Keep(id);", 1)]
    [InlineData("reader.Read(id);", 1)]
    [InlineData("store.Keep(LogText.Sanitize(id));", 0)]
    [InlineData("store.Keep(\"fixed\");", 0)]
    [InlineData("log.LogInformation(\"{Id}\", LogText.Sanitize(id));", 0)]
    [InlineData("log.LogInformation(\"{Id}\", FoldedText.Capped(id, 9));", 0)]
    [InlineData("log.LogInformation(\"{Length}\", id.Length);", 0)]
    [InlineData("log.LogInformation(\"{Number}\", number);", 0)]
    [InlineData("log.LogInformation(\"{Name}\", store.NameOf(id));", 0)]
    [InlineData("Console.WriteLine(id);", 0)]
    public void The_guard_follows_the_text_to_a_log_call(string statement, int expected) =>
        LoggedRaw($$"""
            class C(ILogger log, IStore store, Reader reader) : ControllerBase
            {
                [HttpGet("{id}")] public void Get(string id, int number) { {{statement}} }
            }
            """).Should().HaveCount(expected);

    [Theory]
    [InlineData("class H(ILogger log) : Hub { public void Join(string group) => log.LogDebug(\"{Group}\", group); }", 1)]
    [InlineData("class H(ILogger log) : Hub { private void Join(string group) => log.LogDebug(\"{Group}\", group); }", 0)]
    [InlineData("class S(ILogger log) { public void Join(string group) => log.LogDebug(\"{Group}\", group); }", 0)]
    public void The_guard_starts_at_what_a_client_can_call(string source, int expected) =>
        LoggedRaw(source).Should().HaveCount(expected);

    [Fact]
    public void A_log_call_that_does_not_bind_is_reported()
    {
        var compilation = RepoCompilation.BesideTheApi(new SourceFile("C.cs", "class C(ILogger log) { void M() => log.LogDebug(missing); }"), Support);

        new CallerText(compilation, compilation.SyntaxTrees).Unbound.Should().ContainSingle();
    }

    private static IEnumerable<string> LoggedRaw(string source)
    {
        var compilation = RepoCompilation.BesideTheApi(new SourceFile("C.cs", source), Support);
        var text = new CallerText(compilation, compilation.SyntaxTrees);

        text.Unbound.Should().BeEmpty();
        return text.LoggedRaw();
    }

    /// <summary>The parameters and locals that hold text of a request, followed from call to call.</summary>
    private sealed class CallerText
    {
        private readonly List<Body> _bodies;
        private readonly HashSet<ISymbol> _held = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, List<IMethodSymbol>> _implementations = new(SymbolEqualityComparer.Default);

        public CallerText(CSharpCompilation compilation, IEnumerable<SyntaxTree> trees)
        {
            _bodies = [.. trees.AsParallel().AsOrdered().Select(tree => Body.Of(compilation.GetSemanticModel(tree), tree))];
            foreach (var method in _bodies.SelectMany(body => body.Methods))
            {
                foreach (var declared in Declared(method))
                {
                    if (!_implementations.TryGetValue(declared, out var known))
                        _implementations[declared] = known = [];
                    known.Add(method);
                }

                if (IsEntry(method))
                    _held.UnionWith(method.Parameters.Where(parameter => parameter.Type.SpecialType == SpecialType.System_String));
            }

            while (_bodies.SelectMany(body => body.Flows).Count(Follow) > 0)
            {
            }
        }

        public IEnumerable<string> Unbound => _bodies.SelectMany(body => body.Unbound).Select(Line);

        public IEnumerable<string> LoggedRaw() =>
            _bodies.SelectMany(body => body.Logged).Where(Holds).Select(value => Line(value.Syntax)).Distinct();

        private static string Line(SyntaxNode node)
        {
            var at = node.GetLocation().GetLineSpan();
            return $"{at.Path}:{at.StartLinePosition.Line + 1}";
        }

        private bool Follow(Flow flow) => Holds(flow.Value) && Targets(flow.Into).Count(_held.Add) > 0;

        private IEnumerable<ISymbol> Targets(ISymbol into) =>
            into is IParameterSymbol { ContainingSymbol: IMethodSymbol method } parameter && _implementations.TryGetValue(method.OriginalDefinition, out var bodies)
                ? bodies.Select(body => body.Parameters[parameter.Ordinal]).Prepend(parameter.OriginalDefinition)
                : [into.OriginalDefinition];

        private bool Holds(IOperation? value) => value switch
        {
            IParameterReferenceOperation read => _held.Contains(read.Parameter.OriginalDefinition),
            ILocalReferenceOperation read => _held.Contains(read.Local),
            IConversionOperation conversion => Holds(conversion.Operand),
            IParenthesizedOperation inner => Holds(inner.Operand),
            ICoalesceOperation either => Holds(either.Value) || Holds(either.WhenNull),
            IConditionalOperation either => Holds(either.WhenTrue) || Holds(either.WhenFalse),
            IBinaryOperation { Type.SpecialType: SpecialType.System_String } joined => Holds(joined.LeftOperand) || Holds(joined.RightOperand),
            IInterpolatedStringOperation text => text.Parts.OfType<IInterpolationOperation>().Any(part => Holds(part.Expression)),
            IConditionalAccessOperation access => Holds(access.Operation) && access.Type?.SpecialType == SpecialType.System_String,
            IInvocationOperation { Type.SpecialType: SpecialType.System_String } call when call.TargetMethod.ContainingType.SpecialType == SpecialType.System_String || Names(call.TargetMethod.ContainingType, typeof(Uri)) =>
                Holds(call.Instance) || call.Arguments.Any(argument => Holds(argument.Value)),
            _ => false,
        };

        private static IEnumerable<IMethodSymbol> Declared(IMethodSymbol method)
        {
            for (var overridden = method.OverriddenMethod; overridden is not null; overridden = overridden.OverriddenMethod)
                yield return overridden.OriginalDefinition;
            foreach (var member in method.ContainingType.AllInterfaces.SelectMany(type => type.GetMembers(method.Name)).OfType<IMethodSymbol>())
                if (SymbolEqualityComparer.Default.Equals(method.ContainingType.FindImplementationForInterfaceMember(member), method))
                    yield return member.OriginalDefinition;
        }

        private static bool IsEntry(IMethodSymbol method) =>
            method.GetAttributes().Any(attribute => Derives(attribute.AttributeClass, typeof(HttpMethodAttribute)))
            || method.DeclaredAccessibility == Accessibility.Public && Derives(method.ContainingType, typeof(Hub));

        private static bool Derives(INamedTypeSymbol? type, Type from)
        {
            for (; type is not null; type = type.BaseType)
                if (Names(type, from))
                    return true;
            return false;
        }
    }

    private static bool Names(INamedTypeSymbol symbol, Type type) => symbol.Name == type.Name && symbol.ContainingNamespace?.ToDisplayString() == type.Namespace;

    private sealed record Flow(IOperation Value, ISymbol Into);

    private sealed record Body(List<IMethodSymbol> Methods, List<Flow> Flows, List<IOperation> Logged, List<SyntaxNode> Unbound)
    {
        public static Body Of(SemanticModel model, SyntaxTree tree)
        {
            var body = new Body([], [], [], []);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                switch (node)
                {
                    case MethodDeclarationSyntax or LocalFunctionStatementSyntax when model.GetDeclaredSymbol(node) is IMethodSymbol method:
                        body.Methods.Add(method);
                        break;
                    case InvocationExpressionSyntax { ArgumentList.Arguments.Count: > 0 } when model.GetOperation(node) is IInvocationOperation call:
                        var logs = Names(call.TargetMethod.ContainingType, typeof(LoggerExtensions));
                        foreach (var argument in call.Arguments)
                            if (logs)
                                body.Logged.AddRange(argument.Value is IArrayCreationOperation { Initializer: { } items } ? items.ElementValues : [argument.Value]);
                            else if (argument.Parameter is { Type.SpecialType: SpecialType.System_String } into)
                                body.Flows.Add(new Flow(argument.Value, into));
                        break;
                    case InvocationExpressionSyntax call when call.CalledName() is { } name && name.StartsWith("Log", StringComparison.Ordinal):
                        body.Unbound.Add(call);
                        break;
                    case VariableDeclaratorSyntax { Initializer: { } initial } when model.GetDeclaredSymbol(node) is ILocalSymbol local && model.GetOperation(initial.Value) is { } value:
                        body.Flows.Add(new Flow(value, local));
                        break;
                    case AssignmentExpressionSyntax when model.GetOperation(node) is ISimpleAssignmentOperation { Target: ILocalReferenceOperation { Local: var local } } assigned:
                        body.Flows.Add(new Flow(assigned.Value, local));
                        break;
                }
            }

            return body;
        }
    }
}
