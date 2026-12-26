using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The sign-in name of a source account is often a person's email address, and the log of a server is read by others.
/// No log call of a connector passes one from its settings.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ConnectorLogNamesNobodyGuardTests
{
    private static readonly string[] PersonNames = ["Username", "Email", "PatientUsername"];

    [Fact]
    public void No_connector_logs_the_sign_in_name_of_an_account()
    {
        var compilation = RepoCompilation.Under("src/Connectors");

        RepoSources.Under("src/Connectors")
            .SelectMany(file => Logged(compilation, file.Tree).Select(line => $"{file.Path}:{line}"))
            .Should().BeEmpty("a log line must not say whose account it is about");
    }

    [Theory]
    [InlineData("log.LogInformation(\"{A}\", config.Username);", 1)]
    [InlineData("log.LogWarning(new System.Exception(), \"{A}\", config.Email.Trim());", 1)]
    [InlineData("log.LogInformation(\"{A}\", config?.Username);", 1)]
    [InlineData("log.LogInformation($\"{config.PatientUsername}\");", 1)]
    [InlineData("LoggerExtensions.LogError(log, \"{A}\", config.Username);", 1)]
    [InlineData("log.LogInformation(\"{A}\", config.Server);", 0)]
    [InlineData("System.Console.WriteLine(config.Username);", 0)]
    public void The_guard_finds_a_name_in_a_log_call_only(string statement, int expected)
    {
        var compilation = RepoCompilation.OfSnippet($$"""
            using Microsoft.Extensions.Logging;
            class Config { public string Username, Email, PatientUsername, Server; }
            class C { void M(ILogger log, Config config) { {{statement}} } }
            """);

        Logged(compilation, RepoCompilation.SnippetTree(compilation)).Should().HaveCount(expected);
    }

    private static IEnumerable<int> Logged(CSharpCompilation compilation, SyntaxTree tree)
    {
        var names = tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(name => PersonNames.Contains(name.Identifier.ValueText) && name.Parent is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax)
            .ToList();
        if (names.Count == 0)
            return [];

        var model = compilation.GetSemanticModel(tree);
        return names
            .Where(name => name.Ancestors().OfType<InvocationExpressionSyntax>().Any(call => IsLogCall(model, call)))
            .Select(name => name.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
    }

    /// <summary>A call that does not bind counts when it is spelt like a log call, so a broken reference hides nothing.</summary>
    private static bool IsLogCall(SemanticModel model, InvocationExpressionSyntax call) =>
        model.Bound(call) is IMethodSymbol method
            ? method.ContainingType.Is(typeof(LoggerExtensions)) || method.ContainingType.Is(typeof(ILogger))
            : call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var spelt } && spelt.StartsWith("Log", StringComparison.Ordinal);
}
