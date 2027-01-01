using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <c>is_duplicate</c> projects <c>linked_records</c> onto each linked record, and
/// <c>DuplicateGroupPrimaries.SetPrimariesAsync</c> keeps the two in step. Any other write to a link,
/// whether a primary moved, a link added or a link deleted, can leave a record's flag disagreeing with
/// its link, so each member that writes either is listed here, by the kind of write it makes, with
/// the reason its write cannot.
/// </summary>
/// <remarks>
/// A write is recognised by the symbol it reaches, not by its spelling: an assignment (initializer,
/// compound, null-conditional, deconstruction, <c>ref</c> or <c>out</c>) of the <c>IsDuplicate</c>
/// property of an entity or of <c>LinkedRecordEntity.IsPrimary</c>, an <c>ExecuteUpdate</c> setter
/// selecting either, a construction of <c>LinkedRecordEntity</c> (with <c>new()</c> too), an EF add,
/// attach, update or remove of a link or a collection of them, an <c>ExecuteDelete</c> or
/// <c>ExecuteUpdate</c> over a query of links, an <c>Entry(link).State</c> assignment, and SQL
/// inserting into, updating or deleting from <c>linked_records</c> or setting the flag.
/// <c>patient_insulins</c> has an <c>IsPrimary</c> of its own, which is not one. Migrations are
/// exempt: the backfill sets the flags once, as a migration.
/// <para>
/// Reads are held to the module too: a read decides what it shows by the flag
/// (<c>ReadVisibilityFilter</c>), so a query of the links anywhere else is either a second visibility
/// rule or group bookkeeping the module owns. A read is the <c>LinkedRecords</c> set of a context, a
/// <c>Set&lt;LinkedRecordEntity&gt;()</c>, SQL selecting from or joining <c>linked_records</c>, or a
/// call of the module's <c>ReadSurvivorsAsync</c> or <c>ReadNewestSurvivorAsync</c>, which show rows by their
/// group's primary for their caller.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class DuplicateFlagWriterGuardTests
{
    private const string Data = "src/Infrastructure/Nocturne.Infrastructure.Data";
    private const string Primary = "primary";
    private const string Flag = "flag";
    private const string Add = "add";
    private const string Delete = "delete";

    private static readonly Dictionary<string, string> Writers = new()
    {
        [$"{Data}/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.SetPrimariesAsync ({Primary})"] =
            "moves primaries, then derives the flags from the links",
        [$"{Data}/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.Derive ({Flag})"] =
            "the flag statement: each flag that disagrees with its record's link, set to the link, for a primary move, a link insert or the drift audit's repair",
        [$"{Data}/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.LeaveGroupsAsync ({Delete})"] =
            "deletes the links of records its caller links again and whose flags it then derives, in the same transaction",
        [$"{Data}/Services/Deduplication/DuplicateLinker.cs: DuplicateLinker.LinkChunkAsync ({Add})"] =
            "inserts links, then flags the new non-primary ones in the same transaction",
        [$"{Data}/Services/Deduplication/DuplicateLinker.cs: DuplicateLinker.NoLongerRepeatedAsync ({Primary})"] =
            "writes the event time and the stamp of links, never which one is primary",
        [$"{Data}/Services/Deduplication/DuplicateLinker.cs: DuplicateLinker.PlanLinksAsync ({Add})"] =
            "builds the links LinkChunkAsync inserts and stores none",
        [$"{Data}/Services/Deduplication/LinkedRecordTypes.cs: LinkedRecordTypes.Phase ({Add})"] =
            "builds a pruned singleton's link as the primary of a group of its own: its record stays unflagged",
        [$"{Data}/Services/Deduplication/DuplicateReconciler.cs: DuplicateReconciler.MergePrimariesAsync ({Add})"] =
            "stores those primary links, then moves the merged primaries through SetPrimariesAsync",
        [$"{Data}/Services/Deduplication/DuplicateReconciler.cs: DuplicateReconciler.PruneNextPageAsync ({Delete})"] =
            "deletes only primary links alone in their group: the record is unflagged before and after",
        [$"{Data}/Services/Deduplication/LinkedRecordTypes.cs: LinkedRecordTypes.DeleteOrphanedLinksAsync ({Delete})"] =
            "deletes only links whose record is gone, so no flag is left behind",
        [$"{Data}/Extensions/PurgeExtensions.cs: PurgeExtensions.PurgeAsync ({Delete})"] =
            "deletes a purged row's own link with the row",
        [$"{Data}/Extensions/RetentionPurgeExtensions.cs: RetentionPurgeExtensions.PurgeOlderThanAsync ({Delete})"] =
            "deletes an aged-out row's own link in the row's statement",
        [$"{Data}/Repositories/TombstoneStore.cs: TombstoneStore.EraseSql ({Delete})"] =
            "deletes an erased tombstone's own link in the row's statement",
        [$"{Data}/Repositories/StateSpanRepository.cs: StateSpanRepository.Readable ({Flag})"] =
            "copies the stored flag into an untracked projection of the spans a share may read, which is never saved",
        [$"{Data}/Extensions/WithheldSpanSources.cs: WithheldSpanSources.WithSourceWithheld ({Flag})"] =
            "copies the stored flag into an untracked projection of the spans a history-clamped member may read, which is never saved",
    };

    /// <summary>The deduplication module, whose members may query the links freely.</summary>
    private static readonly string[] Module =
    [
        $"{Data}/Services/Deduplication/DuplicateLinker.cs",
        $"{Data}/Services/Deduplication/DuplicateReconciler.cs",
        $"{Data}/Services/Deduplication/LinkedRecordTypes.cs",
        $"{Data}/Services/Deduplication/DeduplicationAdmin.cs",
        $"{Data}/Services/Deduplication/DuplicateGroupServing.cs",
        $"{Data}/Services/Deduplication/RelayPrimaryRepick.cs",
        $"{Data}/Extensions/DuplicateGroupPrimaries.cs",
    ];

    private static readonly Dictionary<string, string> Readers = new()
    {
        [$"{Data}/Extensions/PurgeExtensions.cs: PurgeExtensions.PurgeAsync"] =
            "selects the purged rows' own links to delete them",
        [$"{Data}/Extensions/SoftDeleteRestoreExtensions.cs: SoftDeleteRestoreExtensions.CoDeletedCopiesAsync"] =
            "finds the group mates a restore brings back with a row, which is group bookkeeping, not visibility",
        [$"{Data}/Repositories/DeletedTreatmentsReader.cs: DeletedTreatmentsReader.WithoutCopies"] =
            "lists one row for the copies a restore brings back together, since a deleted row is flagged too when a live copy took its place",
        [$"{Data}/Repositories/V4/DeviceEventRepository.cs: DeviceEventRepository.ReadLatestByEventTypesAsync"] =
            "serves the survivor of each matching event, so a change whose survivor is of another kind, an insulin change a person recorded for an inferred reservoir change, is still the latest, and a read scoped to a device finds a change whose survivor names no device",
        [$"{Data}/Repositories/V4/DeviceEventRepository.cs: DeviceEventRepository.CountByEventTypesSinceAsync"] =
            "counts the survivors of the matching events, so a change recorded by two sources counts once",
    };

    private const string LinkEntity = "Nocturne.Infrastructure.Data.Entities.LinkedRecordEntity";
    private const string EntityNamespace = "Nocturne.Infrastructure.Data.Entities";
    private const string ContextType = "Nocturne.Infrastructure.Data.NocturneDbContext";
    private const string ModuleType = "Nocturne.Infrastructure.Data.Extensions.DuplicateGroupPrimaries";

    private const string Usings = "using Microsoft.EntityFrameworkCore; using Nocturne.Infrastructure.Data; using Nocturne.Infrastructure.Data.Entities; using Nocturne.Infrastructure.Data.Entities.V4; using Nocturne.Infrastructure.Data.Extensions;\n";

    private const string Support = "public class PatientInsulin { public bool IsPrimary; } public class LinkedRecord { public bool IsPrimary; } public class Response { public List<LinkedRecord> LinkedRecords { get; set; } = []; }";

    private const string Members = "NocturneDbContext db = null!; ";

    /// <summary>The write each EF method name makes to a link, read by both the bound and the unbound check.</summary>
    private static readonly Dictionary<string, string> WriteKinds = new()
    {
        ["ExecuteDelete"] = Delete,
        ["ExecuteDeleteAsync"] = Delete,
        ["ExecuteUpdate"] = Primary,
        ["ExecuteUpdateAsync"] = Primary,
        ["Add"] = Add,
        ["AddRange"] = Add,
        ["AddAsync"] = Add,
        ["AddRangeAsync"] = Add,
        ["Attach"] = Add,
        ["AttachRange"] = Add,
        ["Remove"] = Delete,
        ["RemoveRange"] = Delete,
        ["Update"] = Primary,
        ["UpdateRange"] = Primary,
    };

    private const string Tray = "src/Desktop/Nocturne.Desktop.Tray";

    private const string Tv = "src/Tv/Nocturne.Tv";

    private const string TizenReason = "calls a write method name on a Tizen view, which does not bind in the shared src compilation";

    private const string UnbindableReason = "calls a write method name on a WinUI or XAML-generated type, which does not bind in the shared src compilation";

    /// <summary>Members whose write-method call cannot bind in the shared compilation, and cannot reach the links.</summary>
    private static readonly Dictionary<string, string> Unbindable = new()
    {
        ["src/Aspire/Nocturne.Aspire.Host/Program.cs: Program.Main"] =
            "calls a write method name on an AppHost type generated at build, which does not bind in the shared src compilation",
        [$"{Tray}/TrayIcon/TrayIconManager.cs: TrayIconManager.TrayIconManager"] = UnbindableReason,
        [$"{Tray}/Views/FlyoutWindow.xaml.cs: FlyoutWindow.RefreshContent"] = UnbindableReason,
        [$"{Tray}/Views/MiniChart.xaml.cs: MiniChart.DrawRangeBands"] = UnbindableReason,
        [$"{Tray}/Views/MiniChart.xaml.cs: MiniChart.DrawXAxis"] = UnbindableReason,
        [$"{Tray}/Views/MiniChart.xaml.cs: MiniChart.DrawReadings"] = UnbindableReason,
        [$"{Tv}/AlertOverlay.cs: AlertOverlay.AlertOverlay"] = TizenReason,
        [$"{Tv}/AlertOverlay.cs: AlertOverlay.Rebuild"] = TizenReason,
        [$"{Tv}/AlertOverlay.cs: AlertOverlay.Place"] = TizenReason,
        [$"{Tv}/AlertOverlay.cs: AlertOverlay.LargeCard"] = TizenReason,
        [$"{Tv}/AlertOverlay.cs: AlertOverlay.SmallCard"] = TizenReason,
        [$"{Tv}/AlertOverlay.cs: AlertOverlay.Pill"] = TizenReason,
        [$"{Tv}/AlertOverlay.cs: AlertOverlay.Button"] = TizenReason,
        [$"{Tv}/Look.cs: Look.Words"] = TizenReason,
        [$"{Tv}/Look.cs: Look.Empty"] = TizenReason,
        [$"{Tv}/Look.cs: Look.Button"] = TizenReason,
        [$"{Tv}/SetupWindow.cs: SetupWindow.SetupWindow"] = TizenReason,
        [$"{Tv}/SetupWindow.cs: SetupWindow.Rebuild"] = TizenReason,
        [$"{Tv}/SetupWindow.cs: SetupWindow.Centered"] = TizenReason,
        [$"{Tv}/SetupWindow.cs: SetupWindow.AddScan"] = TizenReason,
        [$"{Tv}/SetupWindow.cs: SetupWindow.AddLogIn"] = TizenReason,
        [$"{Tv}/SetupWindow.cs: SetupWindow.Square"] = TizenReason,
        [$"{Tv}/SetupWindow.cs: SetupWindow.Row"] = TizenReason,
        [$"{Tv}/MainView.cs: MainView.MainView"] = TizenReason,
        [$"{Tv}/MainView.cs: MainView.AddStart"] = TizenReason,
        [$"{Tv}/MainView.cs: MainView.AddNotice"] = TizenReason,
        [$"{Tv}/MainView.cs: MainView.AddColumn"] = TizenReason,
        [$"{Tv}/MainView.cs: MainView.AddPanel"] = TizenReason,
        [$"{Tv}/MainView.cs: MainView.AddRow"] = TizenReason,
        [$"{Tv}/MainView.cs: MainView.AddRing"] = TizenReason,
        [$"{Tv}/GlucoseView.cs: GlucoseView.GlucoseView"] = TizenReason,
        [$"{Tv}/GlucoseView.cs: GlucoseView.AddField"] = TizenReason,
        [$"{Tv}/GlucoseView.cs: GlucoseView.AddValue"] = TizenReason,
        [$"{Tv}/GlucoseView.cs: GlucoseView.AddGraph"] = TizenReason,
        [$"{Tv}/GlucoseView.cs: GlucoseView.AddChart"] = TizenReason,
        [$"{Tv}/GlucoseView.cs: GlucoseView.AddHours"] = TizenReason,
        [$"{Tv}/GlucoseView.cs: GlucoseView.AddBelow"] = TizenReason,
        [$"{Tv}/GlucoseView.cs: GlucoseView.AddPart"] = TizenReason,
    };

    private static readonly IReadOnlyList<SourceFile> Sources = RepoSources.Src
        .Where(s => !s.Path.StartsWith("src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/", StringComparison.Ordinal))
        .ToList();

    private static readonly Lazy<(List<string> Found, List<string> FoundReads, List<string> Unbound)> Scan = new(() =>
    {
        var compilation = RepoCompilation.Under("src");
        var found = new List<string>();
        var reads = new List<string>();
        var unbound = new List<string>();

        foreach (var source in Sources)
        {
            var writes = Writes(compilation, source.Tree);
            found.AddRange(writes.Writes.Select(w => $"{source.Path}: {EnclosingMember.Of(w.Node)} ({w.Kind})"));
            unbound.AddRange(writes.Unbound.Select(node => $"{source.Path}: {EnclosingMember.Of(node)}"));

            if (Module.Contains(source.Path))
                continue;

            var read = Reads(compilation, source.Tree);
            reads.AddRange(read.Reads.Select(node => $"{source.Path}: {EnclosingMember.Of(node)}"));
            unbound.AddRange(read.Unbound.Select(node => $"{source.Path}: {EnclosingMember.Of(node)}"));
        }

        return (found.Distinct().ToList(), reads.Distinct().ToList(), unbound.Distinct().ToList());
    });

    private static IReadOnlyList<string> Found => Scan.Value.Found;

    private static IReadOnlyList<string> FoundReads => Scan.Value.FoundReads;

    [Fact]
    public void NoLinkOrFlagNameIsLeftUnbound()
    {
        Unreported(Scan.Value.Unbound).Should().BeEmpty("a name the scan cannot bind proves nothing about what it writes or reads");
    }

    [Fact]
    public void EveryUnbindableMemberStillHasAnUnboundCall()
    {
        Unbindable.Keys.Except(Scan.Value.Unbound).Should().BeEmpty("a stale entry would silently cover a future unbound call in that member");
    }

    [Fact]
    public void AnUnboundCallOfAWriteMethodInAnUnlistedMemberIsStillReported()
    {
        var compilation = RepoCompilation.OfSnippet(Usings + "class C { void M(Missing db, object l) => db.Add(l); }", Support);
        var unbound = Writes(compilation, RepoCompilation.SnippetTree(compilation)).Unbound
            .Select(node => $"C.cs: {EnclosingMember.Of(node)}");

        Unreported(unbound).Should().Equal("C.cs: C.M");
    }

    private static IReadOnlyList<string> Unreported(IEnumerable<string> unbound) => unbound.Except(Unbindable.Keys).ToList();

    [Fact]
    public void OnlyTheListedMembersWriteLinksOrDuplicateFlags()
    {
        Found.Except(Writers.Keys).Should().BeEmpty(
            "a link written outside DuplicateGroupPrimaries.SetPrimariesAsync can leave is_duplicate disagreeing with it");
    }

    [Fact]
    public void EveryListedMemberStillWrites()
    {
        Writers.Keys.Except(Found).Should().BeEmpty("a stale entry would cover a future writer in that member");
    }

    [Fact]
    public void OnlyTheModuleAndTheListedMembersQueryLinks()
    {
        FoundReads.Except(Readers.Keys).Should().BeEmpty(
            "a read hides duplicates by is_duplicate through ReadVisibilityFilter, never by querying linked_records");
    }

    [Fact]
    public void EveryListedReaderStillQueriesLinks()
    {
        Readers.Keys.Except(FoundReads).Should().BeEmpty("a stale entry would cover a future reader in that member");
        Module.Should().OnlyContain(path => Sources.Any(s => s.Path == path), "a moved module file would exempt nothing");
    }

    [Theory]
    [InlineData("object M() => db.Notes.Where(n => !db.LinkedRecords.Any(l => l.RecordId == n.Id));", true)]
    [InlineData("object M() => db.Set<LinkedRecordEntity>().Count();", true)]
    [InlineData("using Row = Nocturne.Infrastructure.Data.Entities.LinkedRecordEntity;\nclass C { NocturneDbContext db = null!; object M() => db.Set<Row>().Count(); }", true)]
    [InlineData("NocturneDbContext Context => db; object M() => Context.LinkedRecords.Count();", true)]
    [InlineData("string Sql => \"SELECT n.* FROM notes n JOIN linked_records l ON l.record_id = n.id\";", true)]
    [InlineData("string Sql => \"SELECT 1 FROM public.linked_records WHERE NOT is_primary\";", true)]
    [InlineData("string Sql => \"DELETE FROM linked_records WHERE record_id = @id\";", false)]
    [InlineData("object M() => new Response { LinkedRecords = [] };", false)]
    [InlineData("object M() => db.Notes.Where(n => !n.IsDuplicate);", false)]
    [InlineData("object M() => db.Set<NoteEntity>().Count();", false)]
    [InlineData("object M() => DuplicateGroupPrimaries.ReadSurvivorsAsync(db, RecordType.DeviceEvent, db.DeviceEvents, null!, default);", true)]
    [InlineData("using static Nocturne.Infrastructure.Data.Extensions.DuplicateGroupPrimaries;\nclass C { NocturneDbContext db = null!; object M() => ReadNewestSurvivorAsync(db, RecordType.DeviceEvent, db.DeviceEvents, null!, default); }", true)]
    [InlineData("object M() => DuplicateGroupPrimaries.SurvivorsAsync(db, RecordType.DeviceEvent, [], default);", false)]
    public void RecognisesARead(string source, bool read)
    {
        var compilation = RepoCompilation.OfSnippet(Usings + Wrap(source), Support);
        var scan = Reads(compilation, RepoCompilation.SnippetTree(compilation));

        scan.Unbound.Should().BeEmpty();
        scan.Reads.Any().Should().Be(read);
    }

    [Fact]
    public void TheGuardReportsALinkNameItCannotBind()
    {
        var compilation = RepoCompilation.OfSnippet("class C { object M(Missing db) => db.LinkedRecords; }");

        Reads(compilation, RepoCompilation.SnippetTree(compilation)).Unbound.Should().NotBeEmpty();

        var set = RepoCompilation.OfSnippet("class C { object M(Missing db) => db.Set<Row>(); }");

        Reads(set, RepoCompilation.SnippetTree(set)).Unbound.Should().NotBeEmpty();

        var write = RepoCompilation.OfSnippet("class C { void M(Missing l) => l.IsPrimary = true; }");

        Writes(write, RepoCompilation.SnippetTree(write)).Unbound.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("class C { void M(Missing db, LinkedRecordEntity l) => db.Add(l); }")]
    [InlineData("class C { Missing links = null!; void M(object l) => links.Remove(l); }")]
    [InlineData("class C { void M(Missing db) { var links = db.Links; links.AddRange(null!); } }")]
    [InlineData("using Links = Missing;\nclass C { Links links = null!; void M(object l) => links.Add(l); }")]
    [InlineData("class C { void M(Missing db) => db.Set<LinkedRecordEntity>().AddRange(null!); }")]
    [InlineData("class C { Task M(Missing links) => links.ExecuteDeleteAsync(); }")]
    [InlineData("class C { void M(Missing? db, object l) => db?.Update(l); }")]
    public void TheGuardReportsAnUnboundCallOfAWriteMethod(string source)
    {
        var compilation = RepoCompilation.OfSnippet(Usings + source, Support);

        Writes(compilation, RepoCompilation.SnippetTree(compilation)).Unbound.Should().NotBeEmpty();
    }

    [Fact]
    public void TheGuardLeavesAnUnboundCallOfAnotherMethodAlone()
    {
        var compilation = RepoCompilation.OfSnippet(Usings + "class C { void M(Missing db) => db.Count(); }", Support);

        Writes(compilation, RepoCompilation.SnippetTree(compilation)).Unbound.Should().BeEmpty();
    }

    private static string Wrap(string source) =>
        source.StartsWith("using", StringComparison.Ordinal) ? source : $"class C {{ {Members}{source} }}";

    private static (List<SyntaxNode> Reads, List<SyntaxNode> Unbound) Reads(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var reads = new List<SyntaxNode>();
        var unbound = new List<SyntaxNode>();

        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            switch (node)
            {
                case SimpleNameSyntax { Identifier.ValueText: "LinkedRecords" } name:
                    if (model.BoundLoosely(name) is not { } property)
                        unbound.Add(name);
                    else if (property.IsMember(ContextType, "LinkedRecords"))
                        reads.Add(name);
                    break;
                case InvocationExpressionSyntax invocation when model.BoundLoosely(invocation) is IMethodSymbol method:
                    if ((method.IsMember("Microsoft.EntityFrameworkCore.DbContext", "Set") && method.TypeArguments is [var entity] && entity.ToDisplayString() == LinkEntity)
                        || method.IsMember(ModuleType, "ReadSurvivorsAsync") || method.IsMember(ModuleType, "ReadNewestSurvivorAsync"))
                        reads.Add(node);
                    break;
                case InvocationExpressionSyntax invocation when model.BoundLoosely(invocation) is null
                    && InvokedName(invocation) is "Set" or "ReadSurvivorsAsync" or "ReadNewestSurvivorAsync":
                    unbound.Add(node);
                    break;
            }
        }

        foreach (var (node, sql) in SqlLiterals.In(tree))
        {
            if (LinkRead().IsMatch(sql))
                reads.Add(node);
        }

        return (reads, unbound);
    }

    private static string? InvokedName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => null,
    };

    [Theory]
    [InlineData("void M(LinkedRecordEntity l) => l.IsPrimary = true;", Primary)]
    [InlineData("object M() => new LinkedRecordEntity { RecordId = Guid.Empty };", Add)]
    [InlineData("object M() => new LinkedRecordEntity { IsPrimary = true };", Add)]
    [InlineData("LinkedRecordEntity M() => new();", Add)]
    [InlineData("object M() => new LinkedRecord { IsPrimary = true };", null)]
    [InlineData("Task M() => db.LinkedRecords.ExecuteUpdateAsync(s => s.SetProperty(l => l.IsPrimary, true));", Primary)]
    [InlineData("void M(LinkedRecordEntity l) => l.IsPrimary |= true;", Primary)]
    [InlineData("void M(LinkedRecordEntity? l) => l?.IsPrimary = true;", Primary)]
    [InlineData("void M(LinkedRecordEntity l, int n) => (l.IsPrimary, n) = (true, 1);", Primary)]
    [InlineData("void M(LinkedRecordEntity l) => db.LinkedRecords.Add(l);", Add)]
    [InlineData("void M(List<LinkedRecordEntity> l) => db.LinkedRecords.AddRange(l);", Add)]
    [InlineData("void M(LinkedRecordEntity l) => db.LinkedRecords.Remove(l);", Delete)]
    [InlineData("void M(List<LinkedRecordEntity> l) => db.LinkedRecords.RemoveRange(l);", Delete)]
    [InlineData("Task M() => db.LinkedRecords.Where(l => l.RecordId == Guid.Empty).ExecuteDeleteAsync();", Delete)]
    [InlineData("Task M() => Unlinked().ExecuteDeleteAsync(); IQueryable<LinkedRecordEntity> Unlinked() => null!;", Delete)]
    [InlineData("void M(LinkedRecordEntity link) => db.Remove(link);", Delete)]
    [InlineData("void M(List<LinkedRecordEntity> links) => db.RemoveRange(links);", Delete)]
    [InlineData("void M() { foreach (var link in db.LinkedRecords.ToList()) db.Remove(link); }", Delete)]
    [InlineData("void M() { foreach (var link in db.LinkedRecords.ToList()) { db.Attach(link); db.Entry(link).State = EntityState.Deleted; } }", Add, Delete)]
    [InlineData("void M(LinkedRecordEntity link) => db.Entry(link).State = EntityState.Modified;", Primary)]
    [InlineData("void M(LinkedRecordEntity link) => db.Entry(link).State = EntityState.Added;", Add)]
    [InlineData("using static Microsoft.EntityFrameworkCore.EntityState;\nclass C { NocturneDbContext db = null!; void M(LinkedRecordEntity link) => db.Entry(link).State = Deleted; }", Delete)]
    [InlineData("void M(LinkedRecordEntity link) => db.Set<LinkedRecordEntity>().Add(link);", Add)]
    [InlineData("using Row = Nocturne.Infrastructure.Data.Entities.LinkedRecordEntity;\nclass C { NocturneDbContext db = null!; void M(Row link) => db.Set<Row>().Add(link); }", Add)]
    [InlineData("void M(LinkedRecordEntity link) => db.Set<LinkedRecordEntity>().Remove(link);", Delete)]
    [InlineData("Task M() => db.Set<LinkedRecordEntity>().ExecuteDeleteAsync();", Delete)]
    [InlineData("Task M(Guid id) => db.Set<LinkedRecordEntity>().ExecuteUpdateAsync(s => s.SetProperty(l => l.CanonicalId, id));", Primary)]
    [InlineData("string Sql => \"DELETE FROM public.linked_records WHERE id = @id\";", Delete)]
    [InlineData("string Sql => \"INSERT INTO \\\"linked_records\\\" (id) VALUES (@id)\";", Add)]
    [InlineData("string Sql => \"UPDATE \\\"public\\\".\\\"linked_records\\\" SET canonical_id = @c\";", Primary)]
    [InlineData("void M(NoteEntity note) => db.Remove(note);", null)]
    [InlineData("void M(PatientInsulin i) => i.IsPrimary = true;", null)]
    [InlineData("void M(PatientInsulinEntity i, LinkedRecordEntity l) => i.IsPrimary = true;", null)]
    [InlineData("Task M() => db.Notes.Where(n => n.Text == null).ExecuteDeleteAsync();", null)]
    [InlineData("void M(List<LinkedRecordEntity> l, LinkedRecordEntity x) => l.Add(x);", null)]
    [InlineData("bool M(LinkedRecordEntity l) => l.IsPrimary;", null)]
    [InlineData("void M(SensorGlucoseEntity g) => g.IsDuplicate = true;", Flag)]
    [InlineData("object M() => new NoteEntity { IsDuplicate = true };", Flag)]
    [InlineData("NoteEntity M() => new() { IsDuplicate = true };", Flag)]
    [InlineData("void M(IDuplicateFlagged f) => f.IsDuplicate = true;", Flag)]
    [InlineData("void M(NoteEntity? n) => n?.IsDuplicate = true;", Flag)]
    [InlineData("Task M() => db.Notes.ExecuteUpdateAsync(s => s.SetProperty(n => n.IsDuplicate, false));", Flag)]
    [InlineData("object M() => db.Notes.Where(n => !n.IsDuplicate);", null)]
    [InlineData("string Sql => \"UPDATE linked_records SET canonical_id = @c\";", Primary)]
    [InlineData("string Sql => \"INSERT INTO linked_records (id) VALUES (@id)\";", Add)]
    [InlineData("string Sql => \"DELETE FROM linked_records WHERE record_id = @id\";", Delete)]
    [InlineData("string Sql => \"UPDATE notes SET text = @t, is_duplicate = true WHERE id = @id\";", Flag)]
    [InlineData("string Sql => \"SELECT 1 FROM notes WHERE NOT is_duplicate\";", null)]
    [InlineData("string Sql => \"SELECT id FROM linked_records WHERE record_id = ANY(@ids) FOR UPDATE\";", null)]
    public void RecognisesAWrite(string source, params string?[] kinds)
    {
        var compilation = RepoCompilation.OfSnippet(Usings + Wrap(source), Support);
        var scan = Writes(compilation, RepoCompilation.SnippetTree(compilation));

        scan.Unbound.Should().BeEmpty();
        scan.Writes.Select(w => w.Kind).Distinct().Should().BeEquivalentTo((kinds ?? []).OfType<string>());
    }

    /// <summary>A link created with its primary flag set is an add, not a separate write of the flag.</summary>
    private static bool InLinkInitializer(SemanticModel model, SimpleNameSyntax name) =>
        name.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax { Parent: BaseObjectCreationExpressionSyntax creation } }
        && model.GetTypeInfo(creation).Type?.ToDisplayString() == LinkEntity;

    private static (List<(SyntaxNode Node, string Kind)> Writes, List<SyntaxNode> Unbound) Writes(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var writes = new List<(SyntaxNode, string)>();
        var unbound = new List<SyntaxNode>();

        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            switch (node)
            {
                case BaseObjectCreationExpressionSyntax creation when model.GetTypeInfo(creation).Type?.ToDisplayString() == LinkEntity:
                    writes.Add((node, Add));
                    break;
                case SimpleNameSyntax { Identifier.ValueText: "IsDuplicate" or "IsPrimary" } name:
                    if (model.BoundLoosely(name) is not { } property)
                    {
                        unbound.Add(name);
                        break;
                    }

                    var kind = property.IsMemberInNamespace(EntityNamespace, "IsDuplicate") ? Flag
                        : property.IsMember(LinkEntity, "IsPrimary") ? Primary
                        : null;

                    if (kind is not null && !(kind == Primary && InLinkInitializer(model, name)) && (name.Operand().IsWritten() || name.Operand().IsSetPropertySelector(model)))
                        writes.Add((name, kind));
                    break;
                case InvocationExpressionSyntax invocation:
                    if (model.BoundLoosely(invocation) is IMethodSymbol method)
                    {
                        if (LinkSetWrite(model, method, invocation.ArgumentList) is { } write)
                            writes.Add((node, write));
                    }
                    else if ((InvokedName(invocation) is { } called && WriteKinds.ContainsKey(called))
                        || invocation.ToString().Contains("LinkedRecord", StringComparison.Ordinal))
                    {
                        unbound.Add(invocation);
                    }

                    break;
                case AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "State" } access, Right: var state }
                    when model.BoundLoosely(access) is { } stateProperty
                        && stateProperty.IsMember("Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry", "State")
                        && IsLinkType(model.GetTypeInfo(access.Expression).Type)
                        && EntryStateWrite(model.BoundLoosely(state)) is { } entry:
                    writes.Add((node, entry));
                    break;
            }
        }

        foreach (var (node, sql) in SqlLiterals.In(tree))
        {
            if (LinkInsert().IsMatch(sql))
                writes.Add((node, Add));
            else if (LinkDelete().IsMatch(sql))
                writes.Add((node, Delete));
            else if (LinkUpdate().IsMatch(sql))
                writes.Add((node, Primary));
            else if (FlagWrite().IsMatch(sql))
                writes.Add((node, Flag));
        }

        return (writes, unbound);
    }

    /// <summary>
    /// A bulk delete or update counts on any query of links, whether it starts at the link set or at a
    /// helper returning one. A tracked add, attach, update or remove counts on the link set of a
    /// context, or on a context or set whose argument is a link or a collection of them.
    /// </summary>
    private static string? LinkSetWrite(SemanticModel model, IMethodSymbol method, ArgumentListSyntax arguments)
    {
        if (!WriteKinds.TryGetValue(method.Name, out var kind))
            return null;

        if (method.Name.StartsWith("Execute", StringComparison.Ordinal))
            return method.TypeArguments is [var queried] && IsLinkType(queried) ? kind : null;

        var owner = method.ContainingType.OriginalDefinition.ToDisplayString();
        if (owner is not ("Microsoft.EntityFrameworkCore.DbSet<TEntity>" or "Microsoft.EntityFrameworkCore.DbContext"))
            return null;

        return IsLinkType(method.ContainingType) || arguments.Arguments.Any(a => IsLinkType(model.GetTypeInfo(a.Expression).Type)) ? kind : null;
    }

    /// <summary>A link, or an array, collection, query or set of them.</summary>
    private static bool IsLinkType(ITypeSymbol? type) => type switch
    {
        IArrayTypeSymbol array => IsLinkType(array.ElementType),
        INamedTypeSymbol named => named.ToDisplayString() == LinkEntity || named.TypeArguments.Any(IsLinkType),
        _ => false,
    };

    private static string? EntryStateWrite(ISymbol? state) => state is IFieldSymbol { ContainingType.Name: "EntityState" } field
        ? field.Name switch { "Deleted" => Delete, "Added" => Add, "Modified" => Primary, _ => null }
        : null;

    [GeneratedRegex(@"\binsert\s+into\s+(""?public""?\.)?""?linked_records\b", RegexOptions.IgnoreCase)]
    private static partial Regex LinkInsert();

    [GeneratedRegex(@"\bdelete\s+from\s+(""?public""?\.)?""?linked_records\b", RegexOptions.IgnoreCase)]
    private static partial Regex LinkDelete();

    [GeneratedRegex(@"\bupdate\s+(""?public""?\.)?""?linked_records\b", RegexOptions.IgnoreCase)]
    private static partial Regex LinkUpdate();

    [GeneratedRegex(@"\bset\b[^;]*\bis_duplicate\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex FlagWrite();

    [GeneratedRegex(@"(?<!\bdelete\s+)\b(from|join)\s+(""?public""?\.)?""?linked_records\b", RegexOptions.IgnoreCase)]
    private static partial Regex LinkRead();
}
