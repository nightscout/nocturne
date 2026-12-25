using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A member that adds or deletes the row of a passkey, an authenticator, a recovery code or a linked
/// provider identity stages its audit row on the same context, through <c>CredentialAudit</c>.
/// </summary>
/// <remarks>
/// It sees <c>Add</c>, <c>Remove</c> and their range and async forms on the set of one of
/// <see cref="Rows"/>, and an <c>ExecuteDelete</c> over one of them or over a type parameter. It does not
/// see raw SQL, a delete over a type parameter in a file that names none of the sets or rows, a row added
/// or removed through the context itself or through a navigation, the cascade of a deleted subject, a
/// recovery code cancelled by an edit, or whether the row staged is the right one: <c>CredentialAuditTests</c>
/// covers the rows.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class CredentialAuditGuardTests
{
    private const string Entities = "Nocturne.Infrastructure.Data.Entities.";
    private const string Audit = "CredentialAudit";
    private const string DevAdmin =
        "src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs: DevAdminController.";

    private const string DevOnly = "a fixture of the development-only controller, which no released image serves";

    private static readonly string[] Rows =
        ["PasskeyCredentialEntity", "TotpCredentialEntity", "RecoveryCodeEntity", "SubjectOidcIdentityEntity"];

    private static readonly string[] Sets =
        ["PasskeyCredentials", "TotpCredentials", "RecoveryCodes", "SubjectOidcIdentities"];

    private static readonly string[] SetWrites =
        ["Add", "AddAsync", "AddRange", "AddRangeAsync", "Remove", "RemoveRange"];

    private static readonly string[] Deletes = ["ExecuteDelete", "ExecuteDeleteAsync"];

    private static readonly Dictionary<string, string> Unrecorded = new()
    {
        [DevAdmin + "ImportSnapshot"] = DevOnly,
        [DevAdmin + "ImportScopedSnapshot"] = DevOnly,
        [DevAdmin + "SeedTenant"] = DevOnly,
        [DevAdmin + "EnterRecoveryMode"] = DevOnly,
    };

    private static readonly Lazy<IReadOnlyList<Writer>> Src = new(() =>
    {
        var compilation = RepoCompilation.Under("src");
        return RepoSources.Src
            .Where(source => Sets.Concat(Rows).Any(name => source.Text.Contains(name, StringComparison.Ordinal)))
            .SelectMany(source => WritersIn(compilation, source.Tree))
            .ToList();
    });

    [Fact]
    public void EveryMemberThatWritesACredentialRowStagesItsAuditRow() =>
        Src.Value.Where(writer => !writer.Stages).Select(writer => writer.Member).Except(Unrecorded.Keys).Should().BeEmpty(
            "a credential change and its audit row are one commit: stage the row with CredentialAudit in the member that writes");

    [Fact]
    public void EveryUnrecordedEntryStillWritesWithoutARow() =>
        Unrecorded.Keys.Except(Src.Value.Where(writer => !writer.Stages).Select(writer => writer.Member)).Should().BeEmpty(
            "a stale entry would silently cover a future writer in that member");

    [Fact]
    public void TheScanFindsTheWritersOfEachKind()
    {
        const string repositories = "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/";

        Src.Value.Select(writer => writer.Member).Should().Contain(
        [
            repositories + "PasskeyCredentialRepository.cs: PasskeyCredentialRepository.RemoveAsync",
            repositories + "TotpCredentialRepository.cs: TotpCredentialRepository.CreateAsync",
            repositories + "RecoveryCodeRepository.cs: RecoveryCodeRepository.ReplaceAsync",
            repositories + "SubjectRepository.cs: SubjectRepository.StageOidcIdentity",
            repositories + "SubjectRepository.cs: SubjectRepository.RemoveDeadOidcIdentityAsync",
            repositories + "SubjectRepository.cs: SubjectRepository.RemoveFactorAsync",
        ]);
    }

    [Theory]
    [InlineData("db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity());", true)]
    [InlineData("db.SubjectOidcIdentities.Add(new());", true)]
    [InlineData("var set = db.SubjectOidcIdentities; set.RemoveRange(set.ToList());", true)]
    [InlineData("db.SubjectOidcIdentities.Where(i => i.Id == id).ExecuteDelete();", true)]
    [InlineData("db.PasskeyCredentials.Where(i => i.Id == id).ExecuteDeleteAsync();", true)]
    [InlineData("db.OidcProviders.Add(new OidcProviderEntity());", false)]
    [InlineData("new List<SubjectOidcIdentityEntity>().Add(new SubjectOidcIdentityEntity());", false)]
    [InlineData("db.SubjectOidcIdentities.Any(i => i.Id == id);", false)]
    public void TheGuardSeesAWrite(string body, bool seen)
    {
        var writers = WritersOfSnippet($"class C {{ void M(NocturneDbContext db, Guid id) {{ {body} }} }}");

        writers.Select(writer => writer.Member).Should().Equal(seen ? new[] { ": C.M" } : Array.Empty<string>());
    }

    [Fact]
    public void ADeleteOverATypeParameterIsAWrite() =>
        WritersOfSnippet("class C { void M<T>(IQueryable<T> rows) where T : class { rows.ExecuteDelete(); } }")
            .Should().Equal(new Writer(": C.M", Stages: false));

    [Fact]
    public void AMemberThatStagesTheRowIsRecorded() =>
        WritersOfSnippet(
                "class CredentialAudit { public static void Stage() { } }"
                + "class C { void M(NocturneDbContext db) { db.PasskeyCredentials.Add(new()); CredentialAudit.Stage(); } }")
            .Should().Equal(new Writer(": C.M", Stages: true));

    private sealed record Writer(string Member, bool Stages);

    private static IReadOnlyList<Writer> WritersOfSnippet(string source)
    {
        var compilation = RepoCompilation.OfSnippet(
            source,
            """
            global using Microsoft.EntityFrameworkCore;
            global using Nocturne.Infrastructure.Data;
            global using Nocturne.Infrastructure.Data.Entities;
            """);
        return [.. WritersIn(compilation, RepoCompilation.SnippetTree(compilation))];
    }

    private static IEnumerable<Writer> WritersIn(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        return tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression is MemberAccessExpressionSyntax access
                && (SetWrites.Contains(access.Name.Identifier.ValueText) || Deletes.Contains(access.Name.Identifier.ValueText))
                && model.BoundLoosely(call) is IMethodSymbol method && WritesACredential(method))
            .Select(call => new Writer(
                $"{tree.FilePath}: {EnclosingMember.Of(call)}",
                call.Ancestors().OfType<MemberDeclarationSyntax>().First()
                    .DescendantNodes().OfType<IdentifierNameSyntax>().Any(name => name.Identifier.ValueText == Audit)))
            .Distinct();
    }

    private static bool WritesACredential(IMethodSymbol method) =>
        Deletes.Contains(method.Name)
            ? method.TypeArguments is [var row] && (row is ITypeParameterSymbol || IsCredentialRow(row))
            : method.ContainingType is { Name: "DbSet", TypeArguments: [var entity] } && IsCredentialRow(entity);

    private static bool IsCredentialRow(ITypeSymbol type) =>
        Rows.Any(row => type.ToDisplayString() == Entities + row);
}
