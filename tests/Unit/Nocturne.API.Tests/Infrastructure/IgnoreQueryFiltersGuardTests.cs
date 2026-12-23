using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Code lifts only the soft-delete filter, through <see cref="HistoryPage.IncludingDeleted{T}"/>, and
/// the filter hiding inferred sensor starts. Any call with no key or with the tenant key also drops
/// tenant isolation, leaving it to a hand-written predicate with Row Level Security as the only
/// backstop. Outside the API host a call whose keys are all
/// <see cref="NocturneDbContext.SoftDeleteFilterKey"/> or
/// <see cref="NocturneDbContext.InferredSensorSessionFilterKey"/> is allowed (<c>IncludingDeleted</c>
/// itself, the keyed purge helpers and the reads that must see a hidden start), and so is any call in
/// a member listed with the reason it reads past its context's tenant. No code under <c>src/API</c> calls <c>IgnoreQueryFilters</c> in any shape.
/// Migrations are exempt.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class IgnoreQueryFiltersGuardTests
{
    private const string Data = "src/Infrastructure/Nocturne.Infrastructure.Data";
    private const string Migrations = "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/";

    private static readonly Dictionary<string, string> TenantLifts = new()
    {
        [$"{Data}/Repositories/SubjectRepository.cs: SubjectRepository.ScrubTenantRowsAsync"] =
            "scrubs the deleted subject from every tenant's audit trail, membership requests and notices, naming each tenant in turn",
        [$"{Data}/Repositories/SubjectRepository.cs: SubjectRepository.TenantRowsNaming"] =
            "proves no tenant's rows name a subject about to be deleted, naming each tenant in turn",
    };

    private static readonly AllowlistFence ApiCalls = new(
        "IgnoreQueryFilters can drop tenant isolation; use IncludingDeleted()",
        Array.Empty<string>(),
        (compilation, source) => source.Path.StartsWith("src/API/", StringComparison.Ordinal) ? Calls(compilation, source, _ => true) : MemberUses.None);

    private static readonly AllowlistFence Lifts = new(
        "a lift of the tenant filter rests on a hand-written predicate; use IncludingDeleted()",
        TenantLifts,
        (compilation, source) => source.Path.StartsWith("src/API/", StringComparison.Ordinal) || source.Path.StartsWith(Migrations, StringComparison.Ordinal)
            ? MemberUses.None
            : Calls(compilation, source, call => !LiftsOnlyNonTenantKeys(call.Model, call.Use)));

    [Fact]
    public void NoApiCodeCallsIgnoreQueryFilters() => ApiCalls.ShouldAdmitOnlyTheListed();

    [Fact]
    public void OnlyTheListedMembersLiftMoreThanTheSoftDeleteFilter() => Lifts.ShouldAdmitOnlyTheListed();

    [Fact]
    public void EveryListedMemberStillLiftsTheTenantFilter() => Lifts.ShouldHaveNoStaleEntry();

    private const string Usings = """
        global using Microsoft.EntityFrameworkCore;
        global using Nocturne.Infrastructure.Data;
        global using Nocturne.Infrastructure.Data.Entities;
        global using Nocturne.Infrastructure.Data.Extensions;
        public class Other { public const string SoftDeleteFilterKey = "x"; public const string InferredSensorSessionFilterKey = "y"; }
        """;

    [Theory]
    [InlineData("class C { object M(DbContext db) => db.Set<SubjectEntity>().IgnoreQueryFilters(); }", true)]
    [InlineData("class C { object M(IQueryable<SubjectEntity> q) => q.IgnoreQueryFilters([NocturneDbContext.TenantFilterKey]); }", true)]
    [InlineData("class C { object M(IQueryable<SubjectEntity> q) => q.IgnoreQueryFilters([\"tenant_isolation\"]); }", true)]
    [InlineData("class C { object M(IQueryable<SubjectEntity> q) => q.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]); }", true)]
    [InlineData("class C { object? M(IQueryable<SubjectEntity>? q) => q?.IgnoreQueryFilters(); }", true)]
    [InlineData("class C { object M(IQueryable<SubjectEntity> q) => EntityFrameworkQueryableExtensions.IgnoreQueryFilters(q); }", true)]
    [InlineData("using E = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions;\nclass C { object M(IQueryable<SubjectEntity> q) => E.IgnoreQueryFilters(q); }", true)]
    [InlineData("using static Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions;\nclass C { object M(IQueryable<SubjectEntity> q) => q.IgnoreQueryFilters(); }", true)]
    [InlineData("class C { object M(IQueryable<SubjectEntity> q) => q.IgnoreQueryFilters<SubjectEntity>(); }", true)]
    [InlineData("class C { object M(IQueryable<SubjectEntity> q) => (Func<IQueryable<SubjectEntity>>)q.IgnoreQueryFilters; }", true)]
    [InlineData("class C { object M(IQueryable<SubjectEntity> q) => (Func<object>)(() => q.IgnoreQueryFilters()); }", true)]
    [InlineData("class Mine { public void IgnoreQueryFilters() { } } class C { void M(Mine m) => m.IgnoreQueryFilters(); }", false)]
    [InlineData("class C { object M(IQueryable<SubjectEntity> q) => q.AsNoTracking(); }", false)]
    public void DetectsAnyCall(string source, bool expected)
    {
        var found = ApiCalls.FoundIn(new SourceFile("src/API/X.cs", source), Usings);

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected ? ["src/API/X.cs: C.M"] : []);
    }

    [Theory]
    [InlineData("q.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey])", true)]
    [InlineData("q.IgnoreQueryFilters([NocturneDbContext.InferredSensorSessionFilterKey])", true)]
    [InlineData("q.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey, NocturneDbContext.InferredSensorSessionFilterKey])", true)]
    [InlineData("q.IgnoreQueryFilters([NocturneDbContext.InferredSensorSessionFilterKey, NocturneDbContext.TenantFilterKey])", false)]
    [InlineData("q.IgnoreQueryFilters([Db.InferredSensorSessionFilterKey])", true)]
    [InlineData("q.IgnoreQueryFilters([Db.TenantFilterKey])", false)]
    [InlineData("q.IgnoreQueryFilters([Other.InferredSensorSessionFilterKey])", false)]
    [InlineData("q.IgnoreQueryFilters([SoftDeleteFilterKey])", true)]
    [InlineData("q.IgnoreQueryFilters(new[] { NocturneDbContext.SoftDeleteFilterKey })", true)]
    [InlineData("q.IgnoreQueryFilters(new string[] { NocturneDbContext.SoftDeleteFilterKey })", true)]
    [InlineData("EntityFrameworkQueryableExtensions.IgnoreQueryFilters(q, [NocturneDbContext.SoftDeleteFilterKey])", true)]
    [InlineData("q.IgnoreQueryFilters()", false)]
    [InlineData("q?.IgnoreQueryFilters()", false)]
    [InlineData("(Func<object>)q.IgnoreQueryFilters", false)]
    [InlineData("EntityFrameworkQueryableExtensions.IgnoreQueryFilters(q)", false)]
    [InlineData("q.IgnoreQueryFilters([NocturneDbContext.TenantFilterKey])", false)]
    [InlineData("q.IgnoreQueryFilters([\"soft_delete\"])", false)]
    [InlineData("q.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey, NocturneDbContext.TenantFilterKey])", false)]
    [InlineData("q.IgnoreQueryFilters(new[] { NocturneDbContext.SoftDeleteFilterKey, NocturneDbContext.TenantFilterKey })", false)]
    [InlineData("q.IgnoreQueryFilters(keys)", false)]
    [InlineData("q.IgnoreQueryFilters([.. keys])", false)]
    [InlineData("q.IgnoreQueryFilters([])", false)]
    [InlineData("q.IgnoreQueryFilters([Other.SoftDeleteFilterKey])", false)]
    public void AllowsOnlyTheNonTenantKeys(string call, bool allowed)
    {
        var found = Lifts.FoundIn(
            new SourceFile(
                $"{Data}/Repo.cs",
                "using static Nocturne.Infrastructure.Data.NocturneDbContext;\nusing Db = Nocturne.Infrastructure.Data.NocturneDbContext;\n"
                + $"class C {{ object? M(IQueryable<SubjectEntity> q, string[] keys) => {call}; }}"),
            Usings);

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(allowed ? [] : [$"{Data}/Repo.cs: C.M"]);
    }

    [Fact]
    public void ACallTheScanCannotBindIsReported() =>
        ApiCalls.FoundIn(new SourceFile("src/API/X.cs", "class C { object M(Missing m) => m.IgnoreQueryFilters(); }")).Unbound.Should().ContainSingle();

    [Fact]
    public void AMemberThatAlsoLiftsAnAllowedKeyIsStillReported()
    {
        var source = Source(
            "object Keyed(IQueryable<SubjectEntity> q) => q.IgnoreQueryFilters([NocturneDbContext.InferredSensorSessionFilterKey]); "
            + "object Both(IQueryable<SubjectEntity> q) => q.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]).IgnoreQueryFilters();");

        Lifts.Unlisted(source, Usings).Should().Equal($"{Data}/Repositories/SubjectRepository.cs: SubjectRepository.Both");
    }

    [Fact]
    public void AListedMemberThatLiftsOnlyTheSoftDeleteFilterIsStale()
    {
        var source = Source(
            "object ScrubTenantRowsAsync(IQueryable<SubjectEntity> q) => q.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]); "
            + "object TenantRowsNaming(IQueryable<SubjectEntity> q) => q.IgnoreQueryFilters();");

        Lifts.Stale(source, Usings).Should().Equal($"{Data}/Repositories/SubjectRepository.cs: SubjectRepository.ScrubTenantRowsAsync");
    }

    private static SourceFile Source(string members) =>
        new($"{Data}/Repositories/SubjectRepository.cs", $"class SubjectRepository {{ {members} }}");

    private const string Method = nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters);

    /// <summary>The members with a use of the method, a call or a method group, that <paramref name="counts"/>.</summary>
    private static MemberUses Calls(CSharpCompilation compilation, SourceFile source, Func<(SemanticModel Model, ExpressionSyntax Use), bool> counts)
    {
        if (!source.Text.Contains(Method, StringComparison.Ordinal))
            return MemberUses.None;

        var model = compilation.GetSemanticModel(source.Tree);
        var uses = new MemberUses([], []);
        foreach (var name in source.Tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Where(name => name.Identifier.ValueText == Method))
        {
            if (model.BoundLoosely(name) is not { } symbol)
                uses.Unbound.Add($"{source.Path}: {EnclosingMember.Of(name)}");
            else if (symbol.IsMember(typeof(EntityFrameworkQueryableExtensions), Method) && counts((model, name.Operand())))
                uses.Members.Add($"{source.Path}: {EnclosingMember.Of(name)}");
        }

        return uses.Distinct();
    }

    /// <summary>
    /// Whether the call's last argument, its key list in either the extension or the static form, is a
    /// collection holding only <see cref="NocturneDbContext.SoftDeleteFilterKey"/> and
    /// <see cref="NocturneDbContext.InferredSensorSessionFilterKey"/>, at least one. A method group passes no keys.
    /// </summary>
    private static bool LiftsOnlyNonTenantKeys(SemanticModel model, ExpressionSyntax use)
    {
        if (use.Parent is not InvocationExpressionSyntax call || call.ArgumentList.Arguments.LastOrDefault()?.Expression is not { } keys)
            return false;

        IEnumerable<ExpressionSyntax>? elements = keys switch
        {
            CollectionExpressionSyntax collection when collection.Elements.All(e => e is ExpressionElementSyntax) =>
                collection.Elements.Cast<ExpressionElementSyntax>().Select(e => e.Expression),
            ImplicitArrayCreationExpressionSyntax array => array.Initializer.Expressions,
            ArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions,
            _ => null,
        };

        return elements?.ToList() is { Count: > 0 } keyList && keyList.All(key => IsANonTenantKey(model.Bound(key)));
    }

    /// <summary>A key that leaves tenant isolation on: the constant itself, whatever its spelling, and not its text.</summary>
    private static bool IsANonTenantKey(ISymbol? key) =>
        key.IsMember(typeof(NocturneDbContext), nameof(NocturneDbContext.SoftDeleteFilterKey))
        || key.IsMember(typeof(NocturneDbContext), nameof(NocturneDbContext.InferredSensorSessionFilterKey));
}
