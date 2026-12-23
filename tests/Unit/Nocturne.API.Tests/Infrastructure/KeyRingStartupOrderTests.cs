using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Pins that the API protects the Data Protection key ring at startup through one call, the
/// <c>ProtectKeyRing</c> step of <c>DatabaseStartup</c>. Where that step runs, after the migrations
/// and before anything protects or unprotects a payload, is pinned by <c>DatabaseStartupTests</c>;
/// the reason is on <c>DatabaseSteps</c>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class KeyRingStartupOrderTests
{
    private const string KeyRingPass = "KeyRingProtection.RunAsync";
    private const string DatabaseStartupPath = "src/API/Nocturne.API/Services/Database/DatabaseStartup.cs";

    [Fact]
    public void TheKeyRingPassIsCalledOnceAndOnlyByTheDatabaseStartupStep()
    {
        var calls = RepoSources.Under("src/API/Nocturne.API")
            .SelectMany(file => file.Tree.GetRoot()
                .DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Where(call => call.Expression.ToString() is var name
                               && (name == KeyRingPass || name.EndsWith("." + KeyRingPass, StringComparison.Ordinal)))
                .Select(_ => file.Path))
            .ToList();

        calls.Should().Equal([DatabaseStartupPath], "the ProtectKeyRing step is the one place the pass runs");
    }
}
