using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The engine decides an open excursion's acknowledgement, snooze, silence and repeats
/// (docs/alerts/engine-semantics.md §6.5), and the host stores only what an engine action or
/// evaluation returned: <c>ExcursionLifecycle.Store</c> for a tracked row, and the snooze, lapse, silence
/// and repeat writes of <c>AlertRepository</c>, which persist a decision under a compare-and-set on the row
/// the decision read. Each member that writes <c>acknowledged_at</c>, <c>acknowledged_by</c>,
/// <c>acknowledged_app</c>, <c>acknowledgement_given_at</c>, <c>snoozed_until</c>, <c>snooze_count</c>, <c>renotified_at</c>, <c>renotify_count</c>,
/// <c>renotify_level</c>, <c>renotify_cause</c>, <c>silenced_at</c>, <c>renotify_from</c> or <c>watched_until</c> is listed
/// here, by the kind of write it makes, with the reason it may.
/// </summary>
/// <remarks>
/// A write is any assignment of one of those properties of <c>AlertExcursionEntity</c> or
/// <c>AlertInstanceEntity</c>, however it is reached (initializer of any construction, compound,
/// increment, null-conditional, deconstruction, <c>ref</c> or <c>out</c>), an <c>ExecuteUpdate</c>
/// setter selecting one, or SQL that sets one of the columns, quoted or not, or names one in an
/// <c>INSERT</c> column list. A member of another type with the same name is not one. Migrations are
/// exempt. It does not see a write that names the member by string or through EF's change tracker
/// (<c>Entry(row).Property(...).CurrentValue</c>, <c>CurrentValues.SetValues</c>, a
/// <c>SetProperty</c> selector that is not a lambda), reflection, SQL whose column name is built
/// apart from its literal, or an <c>INSERT</c> without a column list.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class ExcursionLifecycleWriterGuardTests
{
    private const string Api = "src/API/Nocturne.API";
    private const string Data = "src/Infrastructure/Nocturne.Infrastructure.Data";
    private const string Assign = "assign";
    private const string Create = "create";
    private const string Set = "set";

    private static readonly Dictionary<string, string> Writers = new()
    {
        [$"{Api}/Services/Alerts/ExcursionLifecycle.cs: ExcursionLifecycle.Store ({Assign})"] =
            "writes the acknowledgement an engine action returned onto the tracked excursion",
        [$"{Data}/Repositories/AlertRepository.cs: AlertRepository.EndLapsedSnoozeAsync ({Set})"] =
            "ends a lapse the engine did not extend, while the snooze still holds the lapse that was decided, with the re-notification it owes in the same write",
        [$"{Data}/Repositories/AlertRepository.cs: AlertRepository.SilenceExcursionAsync ({Set})"] =
            "stores the silence the engine recorded, while the excursion is open and not silent already",
        [$"{Data}/Repositories/AlertRepository.cs: AlertRepository.EndSilenceAsync ({Set})"] =
            "ends a silence the engine found over, while the excursion still holds the silence that was decided, with the re-notification it owes in the same write",
        [$"{Data}/Repositories/AlertTrackerRepository.cs: AlertTrackerRepository.CreateExcursionAsync ({Create})"] =
            "opens the excursion the engine's evaluation opened, silent from its opening when the evaluation found it silent",
        [$"{Data}/Repositories/AlertRepository.cs: AlertRepository.ExtendLapsedSnoozeAsync ({Set})"] =
            "writes the extension the engine decided, while the snooze still holds the lapse that was decided",
        [$"{Data}/Repositories/AlertRepository.cs: AlertRepository.RecordSnoozesAsync ({Set})"] =
            "writes the snoozes the engine decided, all or none, while every instance still holds the snooze and count that were decided",
        [$"{Data}/Repositories/AlertRepository.cs: AlertRepository.RecordRepeatAsync ({Set})"] =
            "records the interval repeat the engine decided, with the send it owes in the same write, while every value the decision read still holds",
        [$"{Data}/Repositories/AlertRepository.cs: AlertRepository.StartRepeatClockAsync ({Set})"] =
            "stores the repeat clock the engine started on an excursion that had none, while it still has none",
        [$"{Data}/Repositories/AlertRepository.cs: AlertRepository.HoldAsync ({Set})"] =
            "keeps the level and cause of the re-notification the engine returned, whose send Do Not Disturb holds back",
        [$"{Data}/Repositories/AlertRepository.cs: AlertRepository.OweMutedOpeningAsync ({Set})"] =
            "moves the repeat clock to the first send of an alert that Do Not Disturb muted, which is the host's to know, with the opening it owes in the same write",
        [$"{Data}/Repositories/AlertTrackerRepository.cs: AlertTrackerRepository.ClearHysteresisAsync ({Assign})"] =
            "stores the repeat clock the engine's evaluation returned for the resume from hysteresis it decided",
        [$"{Data}/Repositories/AlertTrackerRepository.cs: AlertTrackerRepository.WatchExcursionAsync ({Set})"] =
            "stores where the engine's evaluation measures the next gap from, while the excursion still holds the acknowledgement the evaluation read",
        [$"{Data}/Repositories/AlertTrackerRepository.cs: AlertTrackerRepository.EndAcknowledgementAsync ({Set})"] =
            "ends the acknowledgement the engine's evaluation ended after a long gap, while the excursion still holds the one it read, with the re-notification it owes in the same write",
        [$"{Api}/Services/Seeding/SampleDataSeeder.cs: SampleDataSeeder.ExcursionOf ({Create})"] =
            "creates sample alert history: closed excursions, some acknowledged, some silent at their close, which no engine action reaches",
    };

    private static readonly string[] Names =
    [
        "AcknowledgedAt", "AcknowledgedBy", "AcknowledgedApp", "AcknowledgementGivenAt", "SnoozedUntil", "SnoozeCount", "RenotifiedAt", "RenotifyCount", "RenotifyLevel",
        "RenotifyCause", "SilencedAt", "RenotifyFrom", "WatchedUntil",
    ];

    private static readonly string[] Rows =
    [
        "Nocturne.Infrastructure.Data.Entities.AlertExcursionEntity",
        "Nocturne.Infrastructure.Data.Entities.AlertInstanceEntity",
    ];

    private const string Usings = "using Microsoft.EntityFrameworkCore; using Nocturne.Infrastructure.Data.Entities;\n";

    private const string Support = "public class AlertDto { public DateTime? AcknowledgedAt { get; set; } } public class Other { public DateTime? OpenedOwedAt { get; set; } }";

    private static readonly Lazy<(List<string> Found, List<string> Unbound)> Scan = new(() =>
    {
        var compilation = RepoCompilation.Under("src");
        var found = new List<string>();
        var unbound = new List<string>();

        foreach (var file in RepoSources.Src
                     .Where(s => !s.Path.StartsWith("src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/", StringComparison.Ordinal)))
        {
            var scan = Writes(compilation, file.Tree);
            found.AddRange(scan.Writes.Select(w => $"{file.Path}: {EnclosingMember.Of(w.Node)} ({w.Kind})"));
            unbound.AddRange(scan.Unbound.Select(node => $"{file.Path}: {EnclosingMember.Of(node)}"));
        }

        return (found.Distinct().ToList(), unbound);
    });

    [Fact]
    public void OnlyTheListedMembersWriteTheLifecycle()
    {
        Scan.Value.Unbound.Should().BeEmpty("a lifecycle name the scan cannot bind proves nothing about what it writes");
        Scan.Value.Found.Except(Writers.Keys).Should().BeEmpty(
            "an acknowledgement or snooze is written only from what an engine action returned (ExcursionLifecycle)");
    }

    [Fact]
    public void EveryListedMemberStillWrites()
    {
        Writers.Keys.Except(Scan.Value.Found).Should().BeEmpty("a stale entry would cover a future writer in that member");
    }

    [Theory]
    [InlineData("class C { void M(AlertExcursionEntity e) => e.AcknowledgedAt = DateTime.UtcNow; }", Assign)]
    [InlineData("class C { void M(AlertExcursionEntity e) => e.AcknowledgedBy = \"who\"; }", Assign)]
    [InlineData("class C { void M(AlertInstanceEntity i) => i.SnoozedUntil = null; }", Assign)]
    [InlineData("class C { void M(AlertInstanceEntity i) => i.SnoozeCount++; }", Assign)]
    [InlineData("class C { void M(AlertInstanceEntity i) => ++i.SnoozeCount; }", Assign)]
    [InlineData("class C { void M(AlertInstanceEntity i) => i.SnoozeCount += 1; }", Assign)]
    [InlineData("class C { void M(AlertInstanceEntity i) => i.RenotifiedAt = DateTime.UtcNow; }", Assign)]
    [InlineData("class C { void M(AlertInstanceEntity i) => i.RenotifyCount++; }", Assign)]
    [InlineData("class C { void M(AlertExcursionEntity e) => e.RenotifyFrom = DateTime.UtcNow; }", Assign)]
    [InlineData("class C { string Sql => \"UPDATE alert_instances SET renotify_level = 2 WHERE id = @id\"; }", Set)]
    [InlineData("class C { object M() => new AlertExcursionEntity { AcknowledgedAt = DateTime.UtcNow }; }", Create)]
    [InlineData("class C { object M() => new Nocturne.Infrastructure.Data.Entities.AlertInstanceEntity { SnoozeCount = 2 }; }", Create)]
    [InlineData("using Row = Nocturne.Infrastructure.Data.Entities.AlertInstanceEntity;\nclass C { object M() => new Row { SnoozeCount = 2 }; }", Create)]
    [InlineData("class C { AlertInstanceEntity M() => new() { SnoozeCount = 2 }; }", Create)]
    [InlineData("class C { object M() => new AlertDto { AcknowledgedAt = DateTime.UtcNow }; }", null)]
    [InlineData("class C { void M(AlertDto d) => d.AcknowledgedAt = DateTime.UtcNow; }", null)]
    [InlineData("class C { AlertDto M() => new() { AcknowledgedAt = DateTime.UtcNow }; }", null)]
    [InlineData("class C { Task M(IQueryable<AlertInstanceEntity> q) => q.ExecuteUpdateAsync(s => s.SetProperty(i => i.SnoozedUntil, (DateTime?)null)); }", Set)]
    [InlineData("class C { Task M(IQueryable<AlertInstanceEntity> q) => q.ExecuteUpdateAsync(s => s.SetProperty(i => (i.SnoozedUntil), (DateTime?)null)); }", Set)]
    [InlineData("class C { Task M(IQueryable<AlertExcursionEntity> q) => q.ExecuteUpdateAsync(s => s.SetProperty(e => e.OpenedOwedAt, DateTime.UtcNow)); }", null)]
    [InlineData("class C { string Sql => \"UPDATE alert_instances SET snoozed_until = NULL WHERE id = @id\"; }", Set)]
    [InlineData("class C { string Sql => \"UPDATE alert_excursions SET ended_at = now(), acknowledged_by = @who\"; }", Set)]
    [InlineData("class C { string Sql => \"SELECT 1 FROM alert_instances WHERE snoozed_until = @t\"; }", null)]
    [InlineData("class C { bool M(AlertInstanceEntity i) => i.SnoozeCount == 0; }", null)]
    [InlineData("class C { DateTime M(AlertInstanceEntity i) => i.SnoozedUntil!.Value; }", null)]
    [InlineData("class C { void M(AlertExcursionEntity? e) => e?.AcknowledgedAt = DateTime.UtcNow; }", Assign)]
    [InlineData("class C { void M(AlertInstanceEntity i) => (i.SnoozedUntil, i.SnoozeCount) = (null, 1); }", Assign)]
    [InlineData("class C { void M(AlertInstanceEntity i, int x, int y) => (x, (y, i.RenotifyCount)) = (1, (2, 3)); }", Assign)]
    [InlineData("class C { void M(AlertInstanceEntity i) { var (until, count) = (i.SnoozedUntil, i.SnoozeCount); } }", null)]
    [InlineData("class C { void M(AlertInstanceEntity i, DateTime? until, int count) => (until, count) = (i.SnoozedUntil, i.SnoozeCount); }", null)]
    [InlineData("class C { void M(AlertInstanceEntity i, out int n) { n = 0; } void N(AlertInstanceEntity i) => M(i, out i.SnoozeCount); }", Assign)]
    [InlineData("class C { string Sql => \"UPDATE alert_instances SET \\\"snoozed_until\\\" = NULL\"; }", Set)]
    [InlineData("class C { string Sql => \"INSERT INTO alert_instances (id, \\\"snooze_count\\\") VALUES (@id, 0)\"; }", Set)]
    [InlineData("class C { string Sql => \"INSERT INTO alert_excursions (id, acknowledged_at) SELECT id, now() FROM x\"; }", Set)]
    [InlineData("class C { string Sql => \"INSERT INTO alert_excursions (id) SELECT id FROM x WHERE acknowledged_at IS NULL\"; }", null)]
    public void RecognisesAWrite(string source, string? kind)
    {
        var compilation = RepoCompilation.OfSnippet(Usings + source, Support);
        var scan = Writes(compilation, RepoCompilation.SnippetTree(compilation));

        scan.Unbound.Should().BeEmpty();
        scan.Writes.Select(w => w.Kind).Distinct().Should().Equal(kind is null ? [] : [kind]);
    }

    [Fact]
    public void TheGuardReportsAMemberNameItCannotBind()
    {
        var compilation = RepoCompilation.OfSnippet("class C { void M(Missing e) => e.AcknowledgedAt = null; }");

        Writes(compilation, RepoCompilation.SnippetTree(compilation)).Unbound.Should().NotBeEmpty();
    }

    private static (List<(SyntaxNode Node, string Kind)> Writes, List<SyntaxNode> Unbound) Writes(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var writes = new List<(SyntaxNode, string)>();
        var unbound = new List<SyntaxNode>();

        foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Where(name => Names.Contains(name.Identifier.ValueText)))
        {
            if (model.BoundLoosely(name) is not { } symbol)
            {
                unbound.Add(name);
                continue;
            }

            if (!Rows.Any(row => symbol.IsMember(row, name.Identifier.ValueText)))
                continue;

            var target = name.Operand();

            if (target.IsSetPropertySelector(model))
                writes.Add((name, Set));
            else if (target.IsWritten())
                writes.Add((name, name.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } ? Create : Assign));
        }

        foreach (var (node, sql) in SqlLiterals.In(tree))
        {
            if (ColumnWrite().IsMatch(sql) || ColumnInsert().IsMatch(sql))
                writes.Add((node, Set));
        }

        return (writes, unbound);
    }

    [GeneratedRegex(@"\bset\b[^;]*\b(acknowledged_at|acknowledged_by|acknowledged_app|acknowledgement_given_at|snoozed_until|snooze_count|renotified_at|renotify_count|renotify_level|renotify_cause|silenced_at|renotify_from|watched_until)""?\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex ColumnWrite();

    [GeneratedRegex(@"\binsert\s+into\s+[^(;]*\([^);]*\b(acknowledged_at|acknowledged_by|acknowledged_app|acknowledgement_given_at|snoozed_until|snooze_count|renotified_at|renotify_count|renotify_level|renotify_cause|silenced_at|renotify_from|watched_until)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ColumnInsert();
}
