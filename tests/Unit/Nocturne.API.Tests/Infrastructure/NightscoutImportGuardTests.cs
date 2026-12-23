using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Core.Contracts.Events;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Only the migration job says that a write is an import. Only the decomposers' shared base asks, and
/// <see cref="NightscoutDocuments"/>, which does not tell an import from a pull. A write
/// marked so is matched against what write-back sent and leaves out empty doses, which an upload must never be.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class NightscoutImportGuardTests
{
    private static IEnumerable<string> FilesNaming(string member) =>
        RepoSources.Src
            .Where(file => file.Text.Contains(nameof(NightscoutImport), StringComparison.Ordinal))
            .Where(file => file.Tree.GetRoot().DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                .Any(a => a.Name.Identifier.ValueText == member
                    && a.Expression.ToString().EndsWith(nameof(NightscoutImport), StringComparison.Ordinal)))
            .Select(file => file.Path);

    [Fact]
    public void OnlyTheMigrationJobSaysThatAWriteIsAnImport() =>
        FilesNaming(nameof(NightscoutImport.Begin)).Should().BeEquivalentTo(
            ["src/API/Nocturne.API/Services/Migration/MigrationJobService.cs"],
            "a client's upload marked as an import would lose the empty doses and the invalidations it sends");

    [Fact]
    public void OnlyTheDecomposersSharedBaseTellsAnImportFromAPull() =>
        FilesNaming(nameof(NightscoutImport.IsUnderWay)).Should().BeEquivalentTo(
            [
                "src/API/Nocturne.API/Services/V4/DecomposerBase.cs",
                "src/Core/Nocturne.Core.Contracts/Events/NightscoutDocuments.cs",
            ],
            "what an import does differently is decided in one place");
}
