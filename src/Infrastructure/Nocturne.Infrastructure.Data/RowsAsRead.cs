using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data;

/// <summary>A row changed between the read an edit started from and the write of that edit (<see cref="RowsAsRead"/>).</summary>
public sealed class RowChangedSinceReadException(Type type)
    : Exception($"A {type.Name} changed after it was read for an edit.");

/// <summary>
/// Keeps an edit that reads a document, changes some of its fields and writes it back whole from undoing what another
/// writer changed in between: a row is written only at the version the edit read, and the edit is made again from a
/// new read otherwise. Ambient for the reason <see cref="Services.UpstreamFingerprintScope"/> is: the reads and the
/// writes of one document go through many repositories, each with a context of its own.
/// </summary>
/// <remarks>
/// The version is the time of the row's last write, which every write moves, so a write that changes nothing the edit names makes it
/// start again too. A row newer than the edit counts as changed, as the document can have been read without it. One seen
/// by an attempt is not newer than the next attempt, whatever the clock that stamped it says.
/// </remarks>
public static class RowsAsRead
{
    /// <summary>
    /// How often an edit starts again. The attempt after them writes whatever it finds, so a document written without
    /// a pause still takes the edit.
    /// </summary>
    private const int Restarts = 5;

    private static readonly AsyncLocal<Versions?> Current = new();

    /// <summary>
    /// Runs <paramref name="readAndWrite"/>, and again while a row it writes is not as it read it. Every read the written
    /// document is made from belongs in it, and nothing it leaves behind may depend on the attempt before.
    /// </summary>
    public static async Task<T> WritingOverAsync<T>(Func<Task<T>> readAndWrite)
    {
        var seen = new ConcurrentDictionary<(Guid Id, DateTime Version), bool>();
        for (var restarts = 0; restarts < Restarts; restarts++)
        {
            try
            {
                return await WithAsync(new Versions(seen), readAndWrite);
            }
            catch (RowChangedSinceReadException)
            {
            }
        }

        return await WithAsync(null, readAndWrite);
    }

    /// <summary>
    /// Runs <paramref name="write"/>, which reads afresh what it writes, apart from the edit under way: what follows an
    /// edit and only logs its failures would be left undone by a refusal.
    /// </summary>
    public static Task<T> ApartAsync<T>(Func<Task<T>> write) => WithAsync(null, write);

    /// <inheritdoc cref="ApartAsync{T}"/>
    public static Task ApartAsync(Func<Task> write) => ApartAsync(async () =>
    {
        await write();
        return true;
    });

    private static async Task<T> WithAsync<T>(Versions? versions, Func<Task<T>> work)
    {
        var prior = Current.Value;
        Current.Value = versions;
        try
        {
            return await work();
        }
        finally
        {
            versions?.Close();
            Current.Value = prior;
        }
    }

    /// <summary>The versions of the edit under way, or none.</summary>
    internal static Versions? UnderWay => Current.Value is { Closed: false } versions ? versions : null;

    /// <summary>Keeps the version of <paramref name="row"/> as the edit under way read it, which the mapper of each record type calls.</summary>
    internal static void Read(IIdentified row)
    {
        if (UnderWay is { } edit && VersionOf(row) is { } version)
            edit.Read(row.GetType(), row.Id, version);
    }

    /// <summary>The property that holds the version of a row of <paramref name="type"/>, or none.</summary>
    internal static string? VersionProperty(Type type) =>
        typeof(ISystemTimestamped).IsAssignableFrom(type) ? nameof(ISystemTimestamped.SysUpdatedAt)
        : type == typeof(SleepSessionEntity) ? nameof(SleepSessionEntity.UpdatedAt)
        : null;

    private static DateTime? VersionOf(IIdentified row) => row switch
    {
        ISystemTimestamped stamped => stamped.SysUpdatedAt,
        SleepSessionEntity night => night.UpdatedAt,
        _ => null,
    };

    /// <summary>The rows one attempt of an edit read or wrote, each at the version it knows.</summary>
    /// <param name="seen">The versions newer than the attempt that saw them, which the attempts of one edit share.</param>
    internal sealed class Versions(ConcurrentDictionary<(Guid Id, DateTime Version), bool> seen)
    {
        private readonly HashSet<(Guid Id, DateTime Version)> _seenBefore = [.. seen.Keys];
        private readonly ConcurrentDictionary<(Type Type, Guid Id), DateTime> _known = new();
        private readonly DateTime _began = NocturneDbContext.AtStoredPrecision(DateTime.UtcNow);

        /// <summary>Work the edit started and did not wait for can still run in its flow.</summary>
        internal volatile bool Closed;

        internal void Close() => Closed = true;

        /// <summary>The first read stands, as the document is made from it.</summary>
        internal void Read(Type type, Guid id, DateTime version)
        {
            version = NocturneDbContext.AtStoredPrecision(version);
            if (!IsNewer(id, version))
                _known.TryAdd((type, id), version);
        }

        private bool IsNewer(Guid id, DateTime version)
        {
            if (version <= _began || _seenBefore.Contains((id, version)))
                return false;
            seen.TryAdd((id, version), true);
            return true;
        }

        /// <summary>The edit's own writes do not make it start again.</summary>
        internal void Wrote(IIdentified row)
        {
            if (VersionOf(row) is { } version)
                _known[(row.GetType(), row.Id)] = NocturneDbContext.AtStoredPrecision(version);
        }

        /// <summary>
        /// Holds the rows <paramref name="ids"/> of <paramref name="type"/> to the end of the open transaction, and refuses
        /// when one is not as the edit knows it.
        /// </summary>
        /// <exception cref="RowChangedSinceReadException">Another writer changed one.</exception>
        internal async Task HoldAsync(NocturneDbContext context, Type type, IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            if (ids.Count == 0 || !context.Database.IsNpgsql() || VersionProperty(type) is not { } property)
                return;

            var entity = context.Model.FindEntityType(type)!;
            var stored = await context.Database.SqlQueryRaw<StoredVersion>(
                $"""SELECT id AS "Id", {entity.GetProperty(property).GetColumnName()} AS "Version" FROM {entity.GetTableName()} WHERE id = ANY(@ids) ORDER BY id FOR NO KEY UPDATE""",
                new Npgsql.NpgsqlParameter("ids", ids.ToArray())).ToListAsync(ct);
            foreach (var row in stored)
                Check(type, row.Id, row.Version);
        }

        /// <inheritdoc cref="HoldAsync"/>
        internal void Check(Type type, Guid id, DateTime stored)
        {
            stored = NocturneDbContext.AtStoredPrecision(stored);
            if (_known.TryGetValue((type, id), out var known) ? stored != known : IsNewer(id, stored))
                throw new RowChangedSinceReadException(type);
        }
    }

    private sealed record StoredVersion(Guid Id, DateTime Version);
}
