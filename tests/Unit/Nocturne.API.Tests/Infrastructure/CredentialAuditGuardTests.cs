using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A member that adds or deletes the row of a passkey, an authenticator, a recovery code or a linked
/// provider identity stages its audit row on the same context, through <c>CredentialAudit</c>.
/// </summary>
/// <remarks>
/// It sees what <see cref="EntityWrites"/> sees, and an <c>ExecuteDelete</c> over a type parameter. It does
/// not see raw SQL, a row in the initializer of a new subject, a write in a file that names none of the sets
/// or rows, the cascade of a deleted subject, an <c>ExecuteUpdate</c> or a property set on a loaded row (a
/// recovery code is cancelled by one), or whether the row staged is the right one: <c>CredentialAuditTests</c>
/// covers the rows.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class CredentialAuditGuardTests
{
    private const string Audit = "CredentialAudit";
    private const string DevAdmin =
        "src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs: DevAdminController.";

    private const string DevOnly = "a fixture of the development-only controller, which no released image serves";

    private static readonly Type[] Credentials =
        [typeof(PasskeyCredentialEntity), typeof(TotpCredentialEntity), typeof(RecoveryCodeEntity), typeof(SubjectOidcIdentityEntity)];

    private static readonly EntityWrites Writes = new(Credentials);

    private static readonly string[] Rows = [.. Credentials.Select(row => row.Name)];

    /// <summary>The sets, and the navigations of a subject.</summary>
    private static readonly string[] Sets =
        ["PasskeyCredentials", "TotpCredentials", "RecoveryCodes", "OidcIdentities"];

    private static readonly string[] Deletes = ["ExecuteDelete", "ExecuteDeleteAsync"];

    private static readonly string[] Edits = ["ExecuteUpdate", "ExecuteUpdateAsync"];

    private static readonly Dictionary<string, string> Unrecorded = new()
    {
        [DevAdmin + "ImportSnapshot"] = DevOnly,
        [DevAdmin + "ImportScopedSnapshot"] = DevOnly,
        [DevAdmin + "SeedTenant"] = DevOnly,
        [DevAdmin + "EnterRecoveryMode"] = DevOnly,
    };

    private static readonly Lazy<Scan> Src = new(() =>
    {
        var compilation = RepoCompilation.Under("src");
        var scans = RepoSources.Src
            .Where(source => Sets.Concat(Rows).Any(name => source.Text.Contains(name, StringComparison.Ordinal)))
            .Select(source => ScanOf(compilation, source.Tree))
            .ToList();
        return new([.. scans.SelectMany(scan => scan.Writers)], [.. scans.SelectMany(scan => scan.Unbound)]);
    });

    [Fact]
    public void EveryMemberThatWritesACredentialRowStagesItsAuditRow() =>
        Src.Value.Writers.Where(writer => !writer.Stages).Select(writer => writer.Member).Except(Unrecorded.Keys).Should().BeEmpty(
            "a credential change and its audit row are one commit: stage the row with CredentialAudit in the member that writes");

    [Fact]
    public void EveryUnrecordedEntryStillWritesWithoutARow() =>
        Unrecorded.Keys.Except(Src.Value.Writers.Where(writer => !writer.Stages).Select(writer => writer.Member)).Should().BeEmpty(
            "a stale entry would silently cover a future writer in that member");

    [Fact]
    public void EveryWriteOfAFileThatNamesACredentialBinds() =>
        Src.Value.Unbound.Should().BeEmpty("a write the scan cannot bind may be one of a credential row");

    [Fact]
    public void TheScanFindsTheWritersOfEachKind()
    {
        const string repositories = "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/";

        Src.Value.Writers.Select(writer => writer.Member).Should().Contain(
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
    [InlineData("db.Add(new PasskeyCredentialEntity());", true)]
    [InlineData("db.Remove(db.TotpCredentials.First());", true)]
    [InlineData("db.RecoveryCodes.Update(new RecoveryCodeEntity());", true)]
    [InlineData("db.TotpCredentials.Attach(new TotpCredentialEntity());", true)]
    [InlineData("db.Entry(db.RecoveryCodes.First()).State = EntityState.Deleted;", true)]
    [InlineData("db.Subjects.First().OidcIdentities.Add(new());", true)]
    [InlineData("db.Subjects.First().PasskeyCredentials.Clear();", true)]
    [InlineData("db.Subjects.First().TotpCredentials = [];", true)]
    [InlineData("db.RecoveryCodes.Where(c => c.Id == id).ExecuteUpdate(s => s.SetProperty(c => c.UsedAt, DateTime.UtcNow));", false)]
    [InlineData("db.Entry(db.Subjects.First()).State = EntityState.Deleted;", false)]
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

    [Theory]
    [InlineData("class C { void M(Missing db) => db.PasskeyCredentials.Add(new()); }")]
    [InlineData("class C { void M(Missing db, TotpCredentialEntity row) => db.Entry(row).State = EntityState.Deleted; }")]
    public void AWriteThatDoesNotBindIsReported(string source) =>
        ScanOfSnippet(source).Unbound.Should().Equal(": C.M");

    [Fact]
    public void AMemberThatStagesTheRowIsRecorded() =>
        WritersOfSnippet(
                "class CredentialAudit { public static void Stage() { } }"
                + "class C { void M(NocturneDbContext db) { db.PasskeyCredentials.Add(new()); CredentialAudit.Stage(); } }")
            .Should().Equal(new Writer(": C.M", Stages: true));

    private sealed record Writer(string Member, bool Stages);

    private sealed record Scan(IReadOnlyList<Writer> Writers, IReadOnlyList<string> Unbound);

    private static IReadOnlyList<Writer> WritersOfSnippet(string source)
    {
        var scan = ScanOfSnippet(source);
        scan.Unbound.Should().BeEmpty();
        return scan.Writers;
    }

    private static Scan ScanOfSnippet(string source)
    {
        var compilation = RepoCompilation.OfSnippet(
            source,
            """
            global using Microsoft.EntityFrameworkCore;
            global using Nocturne.Infrastructure.Data;
            global using Nocturne.Infrastructure.Data.Entities;
            """);
        return ScanOf(compilation, RepoCompilation.SnippetTree(compilation));
    }

    private static Scan ScanOf(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var writers = tree.GetRoot().DescendantNodes()
            .Where(node => node switch
            {
                InvocationExpressionSyntax call => WritesACredential(model, call),
                AssignmentExpressionSyntax assignment => Writes.IsTrackedWrite(model, assignment),
                _ => false,
            })
            .Select(write => new Writer(
                $"{tree.FilePath}: {EnclosingMember.Of(write)}",
                write.Ancestors().OfType<MemberDeclarationSyntax>().First()
                    .DescendantNodes().OfType<IdentifierNameSyntax>().Any(name => name.Identifier.ValueText == Audit)))
            .Distinct();
        return new([.. writers], [.. EntityWrites.Unbound(model, tree.GetRoot()).Distinct()]);
    }

    private static bool WritesACredential(SemanticModel model, InvocationExpressionSyntax call) =>
        model.BoundLoosely(call) is IMethodSymbol method
        && !Edits.Contains(method.Name)
        && (Writes.IsRowWrite(model, call) || Deletes.Contains(method.Name) && method.TypeArguments is [ITypeParameterSymbol]);
}
