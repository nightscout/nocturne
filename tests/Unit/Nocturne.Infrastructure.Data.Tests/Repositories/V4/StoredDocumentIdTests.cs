using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// The document id a listing, a count and a ranking group by is <see cref="LegacyIdCase.Stored"/> of the id a row holds,
/// whatever case an older build stored it in.
/// </summary>
public class StoredDocumentIdTests : ProfileDocumentCaseFixture
{
    private const string Mixed = "AbCdEf12-3456-4789-8aBc-DeF012345679";

    [Fact]
    public async Task EveryCaseOfADocumentId_IsOneDocumentUnderItsStoredForm_ListedRankedAndCounted()
    {
        var dashless = "ABCDEF123456478980ABCDEF01234567";
        var spelled = new[] { Upper, Mixed, dashless, "507F1F77BCF86CD799439011", "Upload-ABC" };
        var now = DateTime.UtcNow;
        for (var i = 0; i < spelled.Length; i++)
        {
            var row = Settings("seed" + i + ":Default");
            row.Timestamp = now.AddHours(-i);
            _context.TherapySettings.Add(row);
        }

        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        for (var i = 0; i < spelled.Length; i++)
            await _context.Database.ExecuteSqlRawAsync("UPDATE therapy_settings SET legacy_id = {0} WHERE legacy_id = {1}", spelled[i] + ":Default", "seed" + i + ":Default");

        var stored = spelled.Select(id => LegacyIdCase.Stored(id)!).ToArray();
        stored.Should().Equal(Upper.ToLowerInvariant(), Mixed.ToLowerInvariant(), dashless.ToLowerInvariant(), "507F1F77BCF86CD799439011", "Upload-ABC");

        (await _repository.GetDocumentIdsAsync()).Should().Equal(stored, "the order is newest first");
        (await _repository.CountDocumentsAsync()).Should().Be(spelled.Length);
        var listed = await _repository.GetDocumentsAsync(limit: 10, offset: 0, descending: true);
        listed.Should().HaveCount(spelled.Length, "a mixed-case document lists as well as it counts");
        listed.Select(rows => rows.Single().LegacyId).Should().Equal(stored.Select(id => id + ":Default"));
    }

    [Fact]
    public async Task ACopyInAnotherCaseJoinsItsDocument_AndAPageHoldsWholeDocuments()
    {
        var now = DateTime.UtcNow;
        TherapySettingsEntity At(string key, int hoursAgo)
        {
            var row = Settings(key);
            row.Timestamp = now.AddHours(-hoursAgo);
            return row;
        }

        _context.TherapySettings.AddRange(At(Uuid + ":Default", 1), At(Uuid + ":Night", 2), At("other:Default", 3), At("plain:Default", 4));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        await _context.Database.ExecuteSqlRawAsync("UPDATE therapy_settings SET legacy_id = {0} WHERE legacy_id = {1}", Upper + ":Night", Uuid + ":Night");

        (await _repository.GetDocumentsAsync(1, 0, descending: true)).Single().Select(r => r.LegacyId).Should().BeEquivalentTo(Uuid + ":Default", Uuid + ":Night");
        (await _repository.GetDocumentsAsync(1, 1, descending: true)).Single().Single().LegacyId.Should().Be("other:Default");
        (await _repository.GetDocumentsAsync(2, 2, descending: true)).Single().Single().LegacyId.Should().Be("plain:Default");
        (await _repository.GetDocumentsAsync(5, 3, descending: true)).Should().BeEmpty();
    }
}
