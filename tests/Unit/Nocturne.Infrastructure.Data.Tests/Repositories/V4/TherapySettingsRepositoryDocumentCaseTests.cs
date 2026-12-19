using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>A row an older build stored in upper case reads in lower case and is found by either case.</summary>
public class TherapySettingsRepositoryDocumentCaseTests : ProfileDocumentCaseFixture
{
    [Fact]
    public async Task ARowStoredInUpperCaseByAnOlderBuildIsReadWithItsDocumentIdInLowerCase_AndFoundByEitherCase()
    {
        _context.TherapySettings.Add(Settings(Uuid + ":Weekday-ABC"));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        await _context.Database.ExecuteSqlRawAsync("UPDATE therapy_settings SET legacy_id = {0}", Upper + ":Weekday-ABC");

        foreach (var sent in new[] { Uuid, Upper })
        {
            var documents = await _repository.GetDocumentRowsAsync([sent]);
            documents.Keys.Should().Equal(Uuid);
            documents[Uuid].Should().ContainSingle().Which.LegacyId.Should().Be(Uuid + ":Weekday-ABC");
        }

        (await _repository.GetNamedRowsAsync([Uuid, Upper])).Keys.Should().BeEquivalentTo(Uuid, Upper);
    }

    [Fact]
    public async Task AnUpperCaseAndALowerCaseCopyOfADocument_AreListedAndCountedOnce_UnderItsLowerCaseId()
    {
        _context.TherapySettings.AddRange(Settings(Uuid + ":Default"), Settings(Uuid + ":Night"), Settings("other:Default"));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        await _context.Database.ExecuteSqlRawAsync("UPDATE therapy_settings SET legacy_id = {0} WHERE legacy_id = {1}", Upper + ":Night", Uuid + ":Night");

        (await _repository.CountDocumentsAsync()).Should().Be(2);
        (await _repository.GetDocumentIdsAsync()).Should().BeEquivalentTo([Uuid, "other"]);
        var listed = await _repository.GetDocumentsAsync(limit: 10, offset: 0, descending: true);
        listed.Should().HaveCount(2);
        listed.Single(rows => rows.Count == 2).Select(row => row.LegacyId).Should().BeEquivalentTo(Uuid + ":Default", Uuid + ":Night");
        (await _repository.GetNewestDocumentIdAsync()).Should().BeOneOf(Uuid, "other");
    }

    [Fact]
    public async Task ADocumentStoredOnlyInUpperCase_IsListedCountedAndRankedUnderItsLowerCaseId()
    {
        _context.TherapySettings.Add(Settings(Uuid + ":Default"));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        await _context.Database.ExecuteSqlRawAsync("UPDATE therapy_settings SET legacy_id = {0}", Upper + ":Default");

        (await _repository.GetDocumentIdsAsync()).Should().Equal(Uuid);
        (await _repository.GetNewestDocumentIdAsync()).Should().Be(Uuid);
        (await _repository.CountDocumentsAsync()).Should().Be(1);
        (await _repository.GetDocumentsAsync(10, 0, descending: false)).Should().ContainSingle().Which.Should().ContainSingle();
    }

    [Fact]
    public async Task DocumentsAreRankedByTheirNewestRowAcrossTheCasesOfTheirId_ThenByIdBytewise()
    {
        var now = DateTime.UtcNow;
        TherapySettingsEntity At(string key, int hoursAgo)
        {
            var row = Settings(key);
            row.Timestamp = now.AddHours(-hoursAgo);
            return row;
        }

        _context.TherapySettings.AddRange(
            At(Uuid + ":Default", 1), At(Uuid + ":Night", 9), At(Uuid + ":Weekday", 12), At("bb:Default", 3), At("cc:Default", 3));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        await _context.Database.ExecuteSqlRawAsync("UPDATE therapy_settings SET legacy_id = {0} WHERE legacy_id = {1}", Upper + ":Weekday", Uuid + ":Weekday");

        (await _repository.GetDocumentIdsAsync()).Should().Equal(Uuid, "cc", "bb");
        (await _repository.GetNewestDocumentIdAsync()).Should().Be(Uuid);
        (await _repository.GetDocumentsAsync(10, 0, descending: true)).Select(rows => rows.Count).Should().Equal(3, 1, 1);
        (await _repository.GetDocumentsAsync(10, 0, descending: false)).Select(rows => rows[0].LegacyId!.Split(':')[0].ToLowerInvariant())
            .Should().Equal("bb", "cc", Uuid);
        (await _repository.GetDocumentsAsync(1, 1, descending: true)).Single().Single().LegacyId.Should().Be("cc:Default");
    }

    [Fact]
    public async Task WithNoDocuments_NoneIsNewest()
    {
        (await _repository.GetNewestDocumentIdAsync()).Should().BeNull();
        (await _repository.GetDocumentIdsAsync()).Should().BeEmpty();
        (await _repository.CountDocumentsAsync()).Should().Be(0);
    }
}
