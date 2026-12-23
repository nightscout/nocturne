using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>The database, repository and helpers the profile document case tests share.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public abstract class ProfileDocumentCaseFixture : IDisposable
{
    protected static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000006");

    protected const string Uuid = "abcdef12-3456-4789-8abc-def012345678";

    private readonly SqliteTestDatabase _db;
    protected readonly NocturneDbContext _context;
    protected readonly TherapySettingsRepository _repository;

    protected ProfileDocumentCaseFixture()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _repository = new TherapySettingsRepository(
            new TestNocturneDbContextFactory(_context), new TestAuditActor(), NullLogger<TherapySettingsRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    protected string Upper => Uuid.ToUpperInvariant();

    protected TherapySettingsEntity Settings(string legacyId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = TenantId,
        LegacyId = legacyId,
        ProfileName = LegacyIdCase.DocumentIdOf(legacyId) == legacyId ? "Default" : legacyId[(legacyId.IndexOf(':') + 1)..],
        Timestamp = DateTime.UtcNow,
    };

    protected async Task<List<string>> StoredAsync(string table)
    {
        await using var command = _context.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"SELECT legacy_id FROM {table}";
        if (command.Connection!.State != System.Data.ConnectionState.Open)
            await command.Connection.OpenAsync();
        var stored = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            stored.Add(reader.GetString(0));
        return stored;
    }
}
