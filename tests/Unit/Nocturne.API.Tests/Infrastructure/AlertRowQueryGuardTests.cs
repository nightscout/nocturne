using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A notice that a rule cannot be evaluated stands with its excursion ended at <c>infinity</c>,
/// so a query that reads "not ended" or "ends in the future" as a live alert would take it for one.
/// Every query over <c>alert_excursions</c> or <c>alert_instances</c> therefore goes through
/// <see cref="AlertExcursionQueries"/>, writes, or is listed here with the reason it may see a notice.
/// </summary>
/// <remarks>
/// A query is a chain that starts at the <c>AlertExcursions</c> or <c>AlertInstances</c> set of a
/// <c>NocturneDbContext</c>, whatever the receiver is called, or at <c>DbContext.Set</c> of
/// <c>AlertExcursionEntity</c> or <c>AlertInstanceEntity</c>, however the entity is spelt. A table read
/// with no method on it (handed to a <c>Join</c>, kept in a local, returned, cast) counts as an
/// unfiltered query, as does a string literal that reads or writes either table in SQL
/// (<c>FROM</c>, <c>JOIN</c>, <c>UPDATE</c> or <c>INTO</c> before the name). The guard cannot see: a
/// table reached by navigation from another entity (<c>AlertDeliveries.AlertInstance</c>,
/// <c>AlertExcursionMutes.AlertExcursion</c>), whose query must filter through the predicate's
/// sub-queries as <c>HomeAssistantHub</c>'s catch-up does; and SQL whose table name is built from
/// pieces or comes from outside the literal.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class AlertRowQueryGuardTests
{
    private static readonly HashSet<string> Tables = ["AlertExcursions", "AlertInstances"];

    private static readonly HashSet<string> Predicates =
    [
        nameof(AlertExcursionQueries.OfCondition),
        nameof(AlertExcursionQueries.StandingNotices),
        nameof(AlertExcursionQueries.ResolvedNotices),
        nameof(AlertExcursionQueries.OfStandingNotices),
    ];

    private static readonly string PredicateType = typeof(AlertExcursionQueries).FullName!;

    private static readonly string ContextType = typeof(NocturneDbContext).FullName!;

    private const string Usings = "using Microsoft.EntityFrameworkCore; using Nocturne.Infrastructure.Data; using Nocturne.Infrastructure.Data.Entities; using Nocturne.Infrastructure.Data.Entities.V4; using Nocturne.Infrastructure.Data.Extensions;\n";

    private const string Support = "using Nocturne.Infrastructure.Data; public static class ReportDataSources { public const string AlertExcursions = \"x\"; } public class Lease { public NocturneDbContext Context = null!; }";

    private const string Members = "NocturneDbContext db = null!; NocturneDbContext context = null!; NocturneDbContext Db => db; Lease lease = null!; IQueryable<AlertExcursionEntity> q = null!; DateTime now; ";

    private static readonly HashSet<string> Writes = ["Add", "AddRange", "Attach", "Remove", "RemoveRange", "Update"];

    private static readonly HashSet<string> Entities = [typeof(AlertExcursionEntity).FullName!, typeof(AlertInstanceEntity).FullName!];

    private static readonly Regex Sql = new(
        @"\b(?:FROM|JOIN|UPDATE|INTO)\s+(?:""?public""?\.)?""?(?:alert_excursions|alert_instances)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Members that query the tables unfiltered, keyed by file and member, with why a notice is safe there.</summary>
    private static readonly Dictionary<string, string> Allowed = new()
    {
        ["src/API/Nocturne.API/Services/Alerts/AlertAcknowledgementService.cs:AlertAcknowledgementService.HoldOpenExcursionsAsync"] =
            "locks the open rows and reads nothing of them; the reads under the lock leave notices out",
        ["src/API/Nocturne.API/Services/Alerts/AlertDeliveryService.cs:AlertDeliveryService.SendAsync"] =
            "reads the snooze of the instance being dispatched, which may be a notice's",
        ["src/API/Nocturne.API/Services/Alerts/AlertDeliveryService.cs:AlertDeliveryService.UnansweredAsync"] =
            "reads the instance of a named delivery through the relay or of its fallback, whose alert falls back whether or not it is a notice",
        ["src/API/Nocturne.API/Services/Seeding/SampleDataSeeder.cs:SampleDataSeeder.SeedAlertsAsync"] =
            "purges every row of the seeded rules, notices included",
        ["src/API/Nocturne.API/Services/SetupHub/AlertDeliveryCheck.cs:AlertDeliveryCheck.VerifiedAsync"] =
            "reads test fires only (IsTest); a notice is never one",
        ["src/API/Nocturne.API/Services/SetupHub/AlertSetupService.cs:AlertSetupService.ConfirmReceivedAsync"] =
            "reads test fires only (IsTest); a notice is never one",
        ["src/API/Nocturne.API/Services/SetupHub/AlertSetupService.cs:AlertSetupService.StarterTests"] =
            "reads test fires only (IsTest); a notice is never one",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertRepository.cs:AlertRepository.GetInstancesForExcursionAsync"] =
            "the resolution of a named excursion, which resolves a notice as it resolves an excursion",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertRepository.cs:AlertRepository.EnsureInstanceAsync"] =
            "the instance of a named excursion's opening",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertRepository.cs:AlertRepository.TakeUpOwedTransitionAsync"] =
            "writes a named excursion's owed work",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertRepository.cs:AlertRepository.SettleTransitionAsync"] =
            "writes a named excursion's owed work; a notice's opening owes its dispatch as an excursion's does",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertRepository.cs:AlertRepository.GetExcursionRuleAsync"] =
            "reads a named excursion's rule and whether it is a notice",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertRepository.cs:AlertRepository.ResolveInstancesForExcursionAsync"] =
            "the resolution of a named excursion, which resolves a notice as it resolves an excursion",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertRepository.cs:AlertRepository.DestinationsForExcursion"] =
            "the recipients a named excursion was delivered to, which a notice's resolution clears too",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertRepository.cs:AlertRepository.MarkInstanceSuppressedAsync"] =
            "writes a named instance; Do Not Disturb silences a notice as it silences an excursion",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertRuleRepository.cs:AlertRuleRepository.GetScopeClassOfInstanceAsync"] =
            "reads the rule of a named instance being sent through the relay; a notice's rule has a scope class like any other",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertTrackerRepository.cs:AlertTrackerRepository.GetExcursionAsync"] =
            "the engine's own excursion, named by the tracker state; never a notice",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertTrackerRepository.cs:AlertTrackerRepository.CloseExcursionAsync"] =
            "the engine's own excursion, named by the tracker state; never a notice",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertTrackerRepository.cs:AlertTrackerRepository.SetHysteresisStartedAsync"] =
            "the engine's own excursion, named by the tracker state; never a notice",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertTrackerRepository.cs:AlertTrackerRepository.ClearHysteresisAsync"] =
            "the engine's own excursion, named by the tracker state; never a notice",
        ["src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertTrackerRepository.cs:AlertTrackerRepository.GetTrackerStateAsync"] =
            "the engine's own excursion, named by the tracker state; never a notice",
    };

    [Fact]
    public void EveryQueryOverTheAlertRowsGoesThroughThePredicateOrIsListed()
    {
        Unfiltered().Where(member => !Allowed.ContainsKey(member)).Distinct()
            .Should().BeEmpty("a standing notice ends in the future and would read as a live alert; " +
                              "filter the query with AlertExcursionQueries or list the member with a reason");
    }

    [Fact]
    public void EveryListedMemberStillQueriesTheRowsUnfiltered()
    {
        var unfiltered = Unfiltered().ToHashSet();
        Allowed.Keys.Where(member => !unfiltered.Contains(member))
            .Should().BeEmpty("an allowance outlives the query it excuses only by mistake");
    }

    [Theory]
    [InlineData("void M() { db.AlertExcursions.Where(e => e.EndedAt == null).ToList(); }", "f.cs:C.M")]
    [InlineData("void M() { db.AlertInstances.AsNoTracking().OfCondition().ToList(); }", null)]
    [InlineData("void M() { db.AlertExcursions.StandingNotices().Any(); }", null)]
    [InlineData("void M() { AlertExcursionQueries.OfCondition(db.AlertExcursions).ToList(); }", null)]
    [InlineData("void M() { db.AlertExcursions.Add(null!); }", null)]
    [InlineData("string[] S = [ReportDataSources.AlertExcursions];", null)]
    [InlineData("void M() => q.Join(context.AlertExcursions, a => a, b => b, (a, b) => a);", "f.cs:C.M")]
    [InlineData("void M() => q.Join(context.AlertExcursions.OfCondition(), a => a, b => b, (a, b) => a);", null)]
    [InlineData("void M() => q.Join(context.AlertExcursions.AsNoTracking(), a => a, b => b, (a, b) => a);", "f.cs:C.M")]
    [InlineData("void M() { var rows = db.AlertExcursions; rows.Where(e => e.EndedAt == null).ToList(); }", "f.cs:C.M")]
    [InlineData("IQueryable<AlertInstanceEntity> Rows => lease.Context.AlertInstances;", "f.cs:C.Rows")]
    [InlineData("void M() { var rows = (IQueryable<AlertExcursionEntity>)db.AlertExcursions; }", "f.cs:C.M")]
    [InlineData("void M() { Db.AlertExcursions.Where(e => e.EndedAt == null).ToList(); }", "f.cs:C.M")]
    [InlineData("void M() { db.Set<AlertExcursionEntity>().Where(e => e.EndedAt == null).ToList(); }", "f.cs:C.M")]
    [InlineData("void M() { var rows = db.Set<AlertInstanceEntity>(); }", "f.cs:C.M")]
    [InlineData("void M() { var rows = db.Set<Nocturne.Infrastructure.Data.Entities.AlertInstanceEntity>(); }", "f.cs:C.M")]
    [InlineData("using Row = Nocturne.Infrastructure.Data.Entities.AlertInstanceEntity;\nclass C { NocturneDbContext db = null!; void M() { var rows = db.Set<Row>(); } }", "f.cs:C.M")]
    [InlineData("void M() { db.Set<AlertInstanceEntity>().OfCondition().ToList(); }", null)]
    [InlineData("void M() { db.Set<AlertExcursionEntity>().Add(null!); }", null)]
    [InlineData("void M() { db.Set<NoteEntity>().ToList(); }", null)]
    [InlineData("void M() => db.Database.SqlQueryRaw<Guid>(\"SELECT id FROM alert_excursions WHERE ended_at IS NULL\");", "f.cs:C.M")]
    [InlineData("void M() => db.Database.ExecuteSql($\"UPDATE alert_instances SET resolved_at = {now}\");", "f.cs:C.M")]
    [InlineData("string N = \"alert_excursions\";", null)]
    public void FindsAnUnfilteredQuery(string source, string? expected)
    {
        var compilation = RepoCompilation.OfSnippet(Usings + (source.StartsWith("using", StringComparison.Ordinal) ? source : $"class C {{ {Members}{source} }}"), Support);
        var scan = Unfiltered(compilation, "f.cs", RepoCompilation.SnippetTree(compilation));

        scan.Unbound.Should().BeEmpty();
        scan.Members.SingleOrDefault().Should().Be(expected);
    }

    private static readonly Lazy<(List<string> Members, List<string> Unbound)> Scan = new(() =>
    {
        var compilation = RepoCompilation.Under("src");
        var members = new List<string>();
        var unbound = new List<string>();

        foreach (var source in RepoSources.Src.Where(source => !source.Path.Contains("/Migrations/", StringComparison.Ordinal)))
        {
            var scan = Unfiltered(compilation, source.Path, source.Tree);
            members.AddRange(scan.Members);
            unbound.AddRange(scan.Unbound);
        }

        return (members, unbound);
    });

    private static IEnumerable<string> Unfiltered()
    {
        Scan.Value.Unbound.Should().BeEmpty("an alert table name the scan cannot bind proves nothing about what it queries");

        return Scan.Value.Members;
    }

    private static List<string> UnfilteredIn(string source)
    {
        var compilation = RepoCompilation.OfSnippet(Usings + source, Support);
        var scan = Unfiltered(compilation, "f.cs", RepoCompilation.SnippetTree(compilation));

        scan.Unbound.Should().BeEmpty();

        return scan.Members;
    }

    /// <summary>
    /// The reviewer's alias: the clock face's read kept in a local before it is filtered, with no
    /// predicate. A guard that matched only a method chained on the table passed it.
    /// </summary>
    [Fact]
    public void TheGuardSeesATableKeptInALocal()
    {
        const string source = """
            class ClockFaceAlertsController
            {
                NocturneDbContext db = null!; DateTime now; CancellationToken ct;

                async Task GetAlerts()
                {
                    var rows = db.AlertExcursions;
                    var excursions = await rows.AsNoTracking()
                        .Where(e => e.EndedAt == null || e.EndedAt > now)
                        .ToListAsync(ct);
                }
            }
            """;

        UnfilteredIn(source).Should().Equal("f.cs:ClockFaceAlertsController.GetAlerts");
    }

    /// <summary>The reviewer's <c>Set&lt;T&gt;</c>: the tenant overview read through the generic set.</summary>
    [Fact]
    public void TheGuardSeesAGenericSet()
    {
        const string source = """
            class TenantOverviewService
            {
                NocturneDbContext db = null!; DateTime now; CancellationToken ct;

                async Task OverviewAsync()
                {
                    var active = await db.Set<AlertExcursionEntity>().AsNoTracking()
                        .Where(e => e.EndedAt == null || e.EndedAt > now)
                        .ToListAsync(ct);
                }
            }
            """;

        UnfilteredIn(source).Should().Equal("f.cs:TenantOverviewService.OverviewAsync");
    }

    private static (List<string> Members, List<string> Unbound) Unfiltered(CSharpCompilation compilation, string path, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot();
        var unbound = new List<string>();
        var tables = new List<ExpressionSyntax>();

        foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>().Where(name => Tables.Contains(name.Identifier.ValueText)))
        {
            if (model.BoundLoosely(name) is not { } symbol)
                unbound.Add($"{path}:{Member(name)}");
            else if (symbol.IsMember(ContextType, name.Identifier.ValueText))
                tables.Add(name.Operand());
        }

        tables.AddRange(root.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(call => GenericSet(model, call)));

        var queries = tables
            .Where(table => Chain(model, table) is var calls
                            && (calls.Count == 0 || !IsWrite(calls[0]))
                            && !calls.Any(IsPredicate)
                            && !IsPredicateArgument(model, table));
        var sql = root.DescendantTokens()
            .Where(token => token.IsKind(SyntaxKind.StringLiteralToken)
                            || token.IsKind(SyntaxKind.InterpolatedStringTextToken)
                            || token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken)
                            || token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken))
            .Where(token => Sql.IsMatch(token.ValueText))
            .Select(token => token.Parent!);

        var members = queries.Cast<SyntaxNode>().Concat(sql)
            .Select(node => $"{path}:{Member(node)}")
            .Distinct()
            .ToList();

        return (members, unbound);
    }

    /// <summary><c>DbContext.Set&lt;T&gt;()</c> of either alert row type, on a receiver or bare.</summary>
    private static bool GenericSet(SemanticModel model, InvocationExpressionSyntax call) =>
        model.BoundLoosely(call) is IMethodSymbol { Name: "Set", TypeArguments: [var entity] } method
        && method.IsMember("Microsoft.EntityFrameworkCore.DbContext", "Set")
        && Entities.Contains(entity.ToDisplayString());

    private static bool IsWrite(IMethodSymbol? call) =>
        call is { ContainingType.OriginalDefinition.Name: "DbSet" } && Writes.Contains(call.Name);

    private static bool IsPredicate(IMethodSymbol? call) =>
        call is not null && Predicates.Contains(call.Name) && call.ContainingType.ToDisplayString() == PredicateType;

    /// <summary>The table handed to a predicate as its source, in the static form of the call.</summary>
    private static bool IsPredicateArgument(SemanticModel model, ExpressionSyntax table) =>
        table.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } }
        && IsPredicate(model.BoundLoosely(call) as IMethodSymbol);

    /// <summary>The methods called on the table in the query it starts.</summary>
    private static List<IMethodSymbol?> Chain(SemanticModel model, SyntaxNode table)
    {
        var calls = new List<IMethodSymbol?>();
        var node = table;
        while (node.Parent is MemberAccessExpressionSyntax access && access.Expression == node)
        {
            if (access.Parent is InvocationExpressionSyntax call && call.Expression == access)
            {
                calls.Add(model.BoundLoosely(call) as IMethodSymbol);
                node = call;
            }
            else
            {
                node = access;
            }
        }
        return calls;
    }

    private static string Member(SyntaxNode node)
    {
        var member = node.Ancestors().FirstOrDefault(a => a is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax
            or LocalFunctionStatementSyntax or FieldDeclarationSyntax);
        var name = member switch
        {
            MethodDeclarationSyntax m => m.Identifier.ValueText,
            ConstructorDeclarationSyntax => ".ctor",
            PropertyDeclarationSyntax p => p.Identifier.ValueText,
            LocalFunctionStatementSyntax f => f.Identifier.ValueText,
            FieldDeclarationSyntax f => f.Declaration.Variables.First().Identifier.ValueText,
            _ => "?",
        };
        var type = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? "?";
        return $"{type}.{name}";
    }
}
