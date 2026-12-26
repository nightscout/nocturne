using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Match = System.Text.RegularExpressions.Match;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Reads what a step's source writes of the tables write-back sends: the tables of the entities that carry
/// <see cref="Nocturne.Infrastructure.Data.Entities.IWriteBackTracked"/> or <see cref="Nocturne.Infrastructure.Data.Entities.IWriteBackFingerprinted"/>,
/// and those behind the Nightscout profile and food documents write-back upserts
/// (<see cref="V3CollectionTables"/>), taken from the EF model, so a new sendable entity is covered when it is
/// added. Shared by
/// <c>WriteBackEffectDeclarationGuardTests</c> (migrations) and the API tests' guard (jobs and startup data
/// passes), which compile this file and <see cref="MigrationSourceFiles"/> from this project.
/// </summary>
/// <remarks>
/// The match is syntactic, like the other migration guards. It sees SQL text (<c>UPDATE</c>, <c>INSERT INTO</c>,
/// <c>DELETE FROM</c>, <c>MERGE INTO</c>, <c>TRUNCATE</c>), the EF data operations, <c>PagedTenantSql</c>, and in C#
/// a sendable entity type or a <c>DbSet</c> (through any receiver) in a source that also saves, removes, updates or
/// executes a bulk change.
/// A write whose table is not a literal name (an interpolated <c>{table}</c>, a loop variable) is read as a write
/// of a sendable table. It cannot see a write through a type it was not handed, or a table named only at run time,
/// and it does not count a table that holds a sent row's parts and is not sendable itself (<c>treatment_foods</c>).
/// </remarks>
internal static class WriteBackWrites
{
    /// <summary>What a source writes: whether it writes a sendable table, and whether it writes an identity column of one.</summary>
    public readonly record struct Finding(bool Writes, bool Identity, IReadOnlyList<string> Evidence)
    {
        public static Finding None { get; } = new(false, false, []);

        public Finding Or(Finding other) =>
            new(Writes || other.Writes, Identity || other.Identity, [.. Evidence, .. other.Evidence]);
    }

    /// <summary>The sendable tables, their entity and <c>DbSet</c> names, and their identity columns and properties.</summary>
    public sealed record SendableModel(
        IReadOnlySet<string> Tables,
        IReadOnlySet<string> EntityNames,
        IReadOnlySet<string> DbSetNames,
        IReadOnlySet<string> IdentityColumns,
        IReadOnlySet<string> IdentityProperties);

    /// <summary>
    /// The properties of a sendable entity that name the upstream copy of a row: the legacy id and the
    /// Nightscout id, the two fingerprints write-back finds a sent or pulled document by, and the id one was sent under.
    /// </summary>
    private static readonly string[] IdentityPropertyNames =
        ["LegacyId", "OriginalId", "UpstreamFingerprint", "WriteBackSentFingerprint", "WriteBackSentId"];

    public static SendableModel Sendable { get; } = ReadModel();

    private static SendableModel ReadModel()
    {
        using var context = OfflineDbContext.Create();

        var documents = new[] { V3Collection.Profile, V3Collection.Food }
            .SelectMany(collection => V3CollectionTables.Collections[collection].Entities)
            .ToHashSet();
        var sendable = context.Model.GetEntityTypes()
            .Where(e => e.ClrType.IsAssignableTo(typeof(Nocturne.Infrastructure.Data.Entities.IWriteBackTracked))
                || e.ClrType.IsAssignableTo(typeof(Nocturne.Infrastructure.Data.Entities.IWriteBackFingerprinted))
                || e.ClrType.IsAssignableTo(typeof(Nocturne.Infrastructure.Data.Entities.IWriteBackSentId))
                || documents.Contains(e.ClrType))
            .ToList();

        var dbSets = typeof(NocturneDbContext).GetProperties()
            .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
            .ToList();

        return new SendableModel(
            sendable.Select(e => e.GetTableName()!).ToHashSet(StringComparer.Ordinal),
            sendable.Select(e => e.ClrType.Name).ToHashSet(StringComparer.Ordinal),
            dbSets.Where(p => sendable.Any(e => e.ClrType == p.PropertyType.GetGenericArguments()[0]))
                .Select(p => p.Name).ToHashSet(StringComparer.Ordinal),
            sendable.SelectMany(e => IdentityPropertyNames.Select(name => e.FindProperty(name)))
                .OfType<IReadOnlyProperty>().Select(p => p.GetColumnName()).ToHashSet(StringComparer.Ordinal),
            IdentityPropertyNames.ToHashSet(StringComparer.Ordinal));
    }

    private const RegexOptions Sql = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    private const string Table = @"(?<table>[\w.""{}\[\]\\%']+)";

    private static readonly (Regex Pattern, string Operation)[] Statements =
    [
        (new($@"\bUPDATE\s+(?:ONLY\s+)?{Table}\s+(?:AS\s+)?(?:\w+\s+)?SET\b(?=(?<set>[^;]*))", Sql), "UPDATE"),
        (new($@"\bINSERT\s+INTO\s+{Table}", Sql), "INSERT INTO"),
        (new($@"\bDELETE\s+FROM\s+(?:ONLY\s+)?{Table}", Sql), "DELETE FROM"),
        (new($@"\bMERGE\s+INTO\s+(?:ONLY\s+)?{Table}", Sql), "MERGE INTO"),
        (new($@"\bTRUNCATE\s+(?:TABLE\s+)?(?:ONLY\s+)?{Table}", Sql), "TRUNCATE"),
    ];

    private static readonly Regex DataOperation = new(
        @"\.(?<method>UpdateData|InsertData|DeleteData)\s*\((?<arguments>.*?)\)\s*;", RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex PagedForTable = new(
        @"\bPagedTenantSql\s*\.\s*ForTable\s*\(\s*(?:""(?<table>\w+)""|(?<unresolved>[^,)]+))", RegexOptions.Compiled);

    private static readonly Regex PagedForTempBasals = new(@"\bPagedTenantSql\s*\.\s*ForTempBasals\s*\(", RegexOptions.Compiled);

    private static readonly Regex SetProperty = new(
        @"\bSetProperty\s*\(\s*\w+\s*=>\s*\w+\.(?<property>\w+)\b", RegexOptions.Compiled);

    private static readonly Regex Assignment = new(@"\.(?<property>LegacyId|OriginalId)\s*=(?![=>])", RegexOptions.Compiled);

    private static readonly Regex Write = new(
        @"\b(?:ExecuteUpdateAsync|ExecuteDeleteAsync|ExecuteSqlRawAsync|ExecuteSqlAsync|SaveChangesAsync|SaveChanges)\b"
        + @"|\.\s*(?:Remove|RemoveRange|Update|UpdateRange|AddRange)\s*\(", RegexOptions.Compiled);

    /// <summary>What <paramref name="text"/>, a migration's source read through <see cref="MigrationSourceFiles.UpAndItsSql"/>, writes.</summary>
    public static Finding InMigration(string text) => InText(MigrationSourceFiles.WithOnlyCommentsBlanked(text));

    /// <summary>
    /// What a C# source writes. <paramref name="own"/> is the step's own file. Only there is an identity written:
    /// in a file the step only calls into, a legacy id is written by a method the step may not call, so that file
    /// reports its writes and no identity.
    /// </summary>
    public static Finding InSource(string source, bool own)
    {
        var text = MigrationSourceFiles.WithOnlyCommentsBlanked(source);
        var found = InText(text);

        var evidence = new List<string>();
        var identity = false;
        if (Write.IsMatch(MigrationSourceFiles.CodeOnly(source)))
        {
            foreach (var name in Sendable.EntityNames.Where(n => Regex.IsMatch(text, $@"\b{n}\b")))
                evidence.Add($"saves or removes {name}");
            foreach (var name in Sendable.DbSetNames.Where(n =>
                Regex.IsMatch(text, $@"\.\s*{n}\b")))
                evidence.Add($"saves or removes through {name}");
        }

        foreach (Match set in SetProperty.Matches(text))
            if (own && Sendable.IdentityProperties.Contains(set.Groups["property"].Value) && (found.Writes || evidence.Count > 0))
            {
                identity = true;
                evidence.Add($"sets {set.Groups["property"].Value}");
            }

        if (own && evidence.Count > 0)
            foreach (Match assignment in Assignment.Matches(text))
            {
                identity = true;
                evidence.Add($"assigns {assignment.Groups["property"].Value}");
            }

        return (own ? found : found with { Identity = false }).Or(new Finding(evidence.Count > 0, identity, evidence));
    }

    private static Finding InText(string text)
    {
        var evidence = new List<string>();
        var writes = false;
        var identity = false;

        foreach (var (pattern, operation) in Statements)
            foreach (Match statement in pattern.Matches(text))
            {
                var table = MigrationSourceFiles.ResolveTable(statement.Groups["table"].Value);
                if (!Names(table))
                    continue;
                writes = true;
                evidence.Add($"{operation} {table}");
                if (operation == "UPDATE" && SetsIdentityColumn(statement.Groups["set"].Value))
                    identity = true;
            }

        foreach (Match call in DataOperation.Matches(text))
        {
            var table = MigrationSourceFiles.FluentTable(call.Groups["arguments"].Value);
            if (!Names(table))
                continue;
            writes = true;
            evidence.Add($"{call.Groups["method"].Value} {table}");
            if (call.Groups["method"].Value == "UpdateData"
                && Sendable.IdentityColumns.Any(c => call.Groups["arguments"].Value.Contains($"\"{c}\"", StringComparison.Ordinal)))
                identity = true;
        }

        if (PagedForTempBasals.IsMatch(text) && Names("temp_basals"))
        {
            writes = true;
            evidence.Add("PagedTenantSql.ForTempBasals temp_basals");
        }

        foreach (Match call in PagedForTable.Matches(text))
        {
            var table = call.Groups["unresolved"].Success ? MigrationSourceFiles.UnresolvedTable : call.Groups["table"].Value;
            if (!Names(table))
                continue;
            writes = true;
            evidence.Add($"PagedTenantSql.ForTable {table}");
        }

        return new Finding(writes, identity, evidence);
    }

    /// <summary>Whether <paramref name="effect"/> may not be declared by a step whose writes include an identity column.</summary>
    public static bool Refuses(WriteBackEffect effect, bool identity) =>
        identity && effect is WriteBackEffect.ChangesSentRowsLocally or WriteBackEffect.ChangesSentDoseOrTimeLocally;

    /// <summary>Whether a declaration of <see cref="WriteBackEffect.LosesSentIdentity"/> is unfounded: the migration writes no identity column.</summary>
    public static bool RefusesLoss(WriteBackEffect effect, bool identity) =>
        !identity && effect == WriteBackEffect.LosesSentIdentity;

    /// <summary>Whether <paramref name="reason"/> cites a tracking issue, <c>#n</c>.</summary>
    public static bool CitesIssue(string reason) => Regex.IsMatch(reason, @"#\d+");

    /// <summary>Whether <paramref name="table"/> is a sendable table, or one that is not a literal name.</summary>
    private static bool Names(string table) =>
        table == MigrationSourceFiles.UnresolvedTable || Sendable.Tables.Contains(table);

    /// <summary>
    /// Whether an <c>UPDATE</c>'s <c>SET</c> list, up to its <c>WHERE</c>, <c>FROM</c> or <c>RETURNING</c>, or the
    /// next statement a CTE chains, assigns an identity column. It reads the list twice, with its string literals
    /// blanked and as written, and takes either: blanking stops a <c>(</c> or <c>WHERE</c> inside a literal from
    /// cutting the list short, and misses what a quote that is not a literal delimiter (<c>E'\''</c>, <c>$$'$$</c>,
    /// <c>"o'brien"</c>) pairs out of step, which the raw read sees.
    /// </summary>
    private static bool SetsIdentityColumn(string set) =>
        ListAssignsIdentity(Regex.Replace(set, "'(?:[^']|'')*'", "''")) || ListAssignsIdentity(set);

    /// <summary>
    /// A parenthesised group (a subquery) is removed first, so its own <c>FROM</c> or <c>WHERE</c> does not cut the
    /// list short. A row constructor, <c>SET (a, b) = (...)</c>, is read from its column list before the strip. A
    /// quoted column carries its closing quote, <c>\"</c> or <c>""</c>, before the <c>=</c>.
    /// </summary>
    private static bool ListAssignsIdentity(string flat)
    {
        var columnList = Regex.Matches(flat, @"(?:^|,)\s*\(\s*([\w\s,.\\""]+)\)\s*=(?!=)")
            .Any(m => Sendable.IdentityColumns.Any(c => Regex.IsMatch(m.Groups[1].Value, $@"(?<![\w.]){c}(?!\w)", RegexOptions.IgnoreCase)));
        if (columnList)
            return true;
        for (var previous = ""; previous != flat;)
        {
            previous = flat;
            flat = Regex.Replace(flat, @"\([^()]*\)", " ");
        }

        var end = Regex.Match(flat, @"\b(?:WHERE|FROM|RETURNING|UPDATE|INSERT|DELETE|MERGE)\b", RegexOptions.IgnoreCase);
        var list = end.Success ? flat[..end.Index] : flat;
        return Sendable.IdentityColumns.Any(c => Regex.IsMatch(list, $@"(?<![\w.])(?:\\?""|"""")?{c}(?:\\?""|"""")?\s*=", RegexOptions.IgnoreCase));
    }
}
