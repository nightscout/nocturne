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
/// a line break in it would forge a log line. The guard follows parameters, locals and results. It does
/// not follow an object or a collection that holds the text, so the fields of a body, a header and a
/// query read from <c>Request</c> are for the author of the line to clean, and so is an argument of a
/// <see cref="LoggerMessageAttribute"/> method.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class CallerTextInLogGuardTests
{
    /// <summary>The roots that a request's text can reach. A host outside them does not bind here.</summary>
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
        class Relay(IStore store)
        {
            public void Last(string id) => store.Keep(id);
            public void Middle(string id) => Last(id);
            public void First(string id) => Middle(id);
        }
        abstract class TenantHub : Hub;
        abstract class Reader { public abstract void Read(string id); }
        class LoggingReader(ILogger log) : Reader { public override void Read(string key) => log.LogDebug("{Key}", key); }
        """;

    [Fact]
    public void No_log_call_writes_the_text_of_a_request_as_it_was_sent()
    {
        var text = new CallerText(RepoCompilation.Under("src"), Sources.SelectMany(RepoSources.Under).Select(file => file.Tree));

        text.Unbound.Should().BeEmpty("the guard cannot follow a text into a call that it cannot bind");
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
    [InlineData("relay.First(id);", 1)]
    [InlineData("static string Show(string it) => $\"<{it}>\"; log.LogDebug(\"{Id}\", Show(id));", 1)]
    [InlineData("static string Show(string it) { return it; } log.LogDebug(\"{Id}\", Show(id));", 1)]
    [InlineData("static async Task<string> Show(string it) { await Task.Yield(); return it; } log.LogDebug(\"{Id}\", await Show(id).ConfigureAwait(false));", 1)]
    [InlineData("static string Show(string it) => it; Show(id); log.LogDebug(\"{Id}\", Show(\"fixed\"));", 0)]
    [InlineData("static string Show(string it) => LogText.Sanitize(it); log.LogDebug(\"{Id}\", Show(id));", 0)]
    [InlineData("string other = \"\"; other ??= id; log.LogDebug(\"{Id}\", other);", 1)]
    [InlineData("string other = \"\"; other += id; log.LogDebug(\"{Id}\", other);", 1)]
    [InlineData("if (id is { } given) log.LogDebug(\"{Id}\", given);", 1)]
    [InlineData("log.LogDebug(\"{Id}\", number switch { 1 => \"one\", _ => id });", 1)]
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
            class C(ILogger log, IStore store, Reader reader, Relay relay) : ControllerBase
            {
                [HttpGet("{id}")] public void Get(string id, int number) { {{statement}} }
            }
            """).Should().HaveCount(expected);

    [Theory]
    [InlineData("class H(ILogger log) : Hub { public void Join(string group) => log.LogDebug(\"{Group}\", group); }", 1)]
    [InlineData("class H(ILogger log) : TenantHub { public void Join(string group) => log.LogDebug(\"{Group}\", group); }", 1)]
    [InlineData("class H(ILogger log) : Hub { private void Join(string group) => log.LogDebug(\"{Group}\", group); }", 0)]
    [InlineData("class S(ILogger log) { public void Join(string group) => log.LogDebug(\"{Group}\", group); }", 0)]
    [InlineData("static class FoldedText { public static string Fold(string it) => it; } class C(ILogger log) : ControllerBase { [HttpGet] public void Get(string id) => log.LogDebug(\"{Id}\", FoldedText.Fold(id)); }", 0)]
    public void The_guard_starts_at_what_a_client_can_call_and_ends_at_the_sanitiser(string source, int expected) =>
        LoggedRaw(source).Should().HaveCount(expected);

    [Theory]
    [InlineData("store.Forget(id)")]
    [InlineData("new Store(id)")]
    public void A_call_that_does_not_bind_is_reported(string call)
    {
        var compilation = RepoCompilation.BesideTheApi(new SourceFile("C.cs", $"class C(IStore store) {{ void M(string id) => {call}; }}"), Support);

        new CallerText(compilation, compilation.SyntaxTrees).Unbound.Should().ContainSingle();
    }

    private static IEnumerable<string> LoggedRaw(string source)
    {
        var compilation = RepoCompilation.BesideTheApi(new SourceFile("C.cs", source), Support);
        var text = new CallerText(compilation, compilation.SyntaxTrees);

        text.Unbound.Should().BeEmpty();
        return text.LoggedRaw();
    }

    /// <summary>The parameters, locals and results that hold text of a request, followed from call to call.</summary>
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
                    _held.UnionWith(method.Parameters.Where(parameter => IsText(parameter.Type)));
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

        private IEnumerable<ISymbol> Targets(ISymbol into)
        {
            yield return into.OriginalDefinition;
            switch (into)
            {
                case IMethodSymbol method:
                    foreach (var declared in Declared(method))
                        yield return declared;
                    break;
                case IParameterSymbol { ContainingSymbol: IMethodSymbol method } parameter:
                    if (_implementations.TryGetValue(method.OriginalDefinition, out var bodies))
                        foreach (var body in bodies)
                            yield return body.Parameters[parameter.Ordinal];
                    break;
            }
        }

        private bool Holds(IOperation? value) => value switch
        {
            IParameterReferenceOperation read => _held.Contains(read.Parameter.OriginalDefinition),
            ILocalReferenceOperation read => _held.Contains(read.Local),
            IConversionOperation conversion => Holds(conversion.Operand),
            IAwaitOperation awaited => Holds(awaited.Operation),
            ICoalesceOperation either => Holds(either.Value) || Holds(either.WhenNull),
            IConditionalOperation either => Holds(either.WhenTrue) || Holds(either.WhenFalse),
            ISwitchExpressionOperation choice => choice.Arms.Any(arm => Holds(arm.Value)),
            IBinaryOperation { Type.SpecialType: SpecialType.System_String } joined => Holds(joined.LeftOperand) || Holds(joined.RightOperand),
            IInterpolatedStringOperation text => text.Parts.OfType<IInterpolationOperation>().Any(part => Holds(part.Expression)),
            IConditionalAccessOperation { Type.SpecialType: SpecialType.System_String } access => Holds(access.Operation) || Holds(access.WhenNotNull),
            IInvocationOperation { Type.SpecialType: SpecialType.System_String } call when call.TargetMethod.ContainingType is { SpecialType: SpecialType.System_String } or { Name: nameof(Uri) } =>
                Holds(call.Instance) || call.Arguments.Any(argument => Holds(argument.Value)),
            IInvocationOperation { TargetMethod.Name: nameof(Task.ConfigureAwait) } task => Holds(task.Instance),
            IInvocationOperation call => _held.Contains(call.TargetMethod.OriginalDefinition) && call.Arguments.Any(argument => Holds(argument.Value)),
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
            method.GetAttributes().Any(attribute => attribute.AttributeClass.IsOrDerivesFrom(typeof(HttpMethodAttribute).FullName!))
            || method.DeclaredAccessibility == Accessibility.Public && method.ContainingType.IsOrDerivesFrom(typeof(Hub).FullName!);
    }

    private static bool IsText(ITypeSymbol? type) =>
        type?.SpecialType == SpecialType.System_String
        || type is INamedTypeSymbol { Name: nameof(Task) or nameof(ValueTask), TypeArguments: [{ SpecialType: SpecialType.System_String }] };

    private sealed record Flow(IOperation Value, ISymbol Into);

    private sealed record Body(List<IMethodSymbol> Methods, List<Flow> Flows, List<IOperation> Logged, List<SyntaxNode> Unbound)
    {
        public static Body Of(SemanticModel model, SyntaxTree tree)
        {
            var body = new Body([], [], [], []);
            foreach (var node in tree.GetRoot().DescendantNodes())
                body.Read(model, node);

            return body;
        }

        private void Read(SemanticModel model, SyntaxNode node)
        {
            switch (node)
            {
                case MethodDeclarationSyntax { ExpressionBody: var text } when model.GetDeclaredSymbol(node) is IMethodSymbol method:
                    Methods.Add(method);
                    AddResult(model, method, text?.Expression);
                    break;
                case LocalFunctionStatementSyntax { ExpressionBody: var text } when model.GetDeclaredSymbol(node) is IMethodSymbol method:
                    AddResult(model, method, text?.Expression);
                    break;
                case ReturnStatementSyntax { Expression: { } result } when model.GetEnclosingSymbol(node.SpanStart) is IMethodSymbol { MethodKind: not MethodKind.AnonymousFunction } method:
                    AddResult(model, method, result);
                    break;
                case InvocationExpressionSyntax { ArgumentList.Arguments.Count: > 0 } call:
                    switch (model.GetOperation(node))
                    {
                        case IInvocationOperation bound when IsLogCall(bound.TargetMethod):
                            foreach (var argument in bound.Arguments)
                                Logged.AddRange(argument.Value is IArrayCreationOperation { Initializer: { } items } ? items.ElementValues : [argument.Value]);
                            break;
                        case IInvocationOperation bound:
                            AddArguments(bound.Arguments);
                            break;
                        case IInvalidOperation:
                            Unbound.Add(call);
                            break;
                    }

                    break;
                case BaseObjectCreationExpressionSyntax { ArgumentList.Arguments.Count: > 0 } created:
                    if (model.GetOperation(node) is IObjectCreationOperation made)
                        AddArguments(made.Arguments);
                    else if (model.GetOperation(node) is IInvalidOperation)
                        Unbound.Add(created);
                    break;
                case VariableDeclaratorSyntax { Initializer: { } initial } when model.GetDeclaredSymbol(node) is ILocalSymbol declared:
                    AddFlow(model.GetOperation(initial.Value), declared);
                    break;
                case IsPatternExpressionSyntax when model.GetOperation(node) is IIsPatternOperation { Pattern: IRecursivePatternOperation { DeclaredSymbol: { } declared } } matched:
                    AddFlow(matched.Value, declared);
                    break;
                case AssignmentExpressionSyntax when model.GetOperation(node) is IAssignmentOperation assigned:
                    AddFlow(assigned.Value, assigned.Target switch
                    {
                        ILocalReferenceOperation target => target.Local,
                        IParameterReferenceOperation target => target.Parameter,
                        _ => null,
                    });
                    break;
            }
        }

        private void AddResult(SemanticModel model, IMethodSymbol method, ExpressionSyntax? result)
        {
            if (result is not null && IsText(method.ReturnType) && !(method.ContainingType is { Name: nameof(LogText) or nameof(FoldedText) }))
                AddFlow(model.GetOperation(result), method);
        }

        private void AddArguments(IEnumerable<IArgumentOperation> arguments)
        {
            foreach (var argument in arguments)
                if (argument.Parameter is { } into && IsText(into.Type))
                    AddFlow(argument.Value, into);
        }

        private void AddFlow(IOperation? value, ISymbol? into)
        {
            if (value is not null && into is not null)
                Flows.Add(new Flow(value, into));
        }

        /// <summary>The type of an extension block has no name to compare.</summary>
        private static bool IsLogCall(IMethodSymbol method) =>
            method.ContainingType is { IsExtension: false } type && (type.Is(typeof(LoggerExtensions)) || type.Is(typeof(ILogger)));
    }
}
