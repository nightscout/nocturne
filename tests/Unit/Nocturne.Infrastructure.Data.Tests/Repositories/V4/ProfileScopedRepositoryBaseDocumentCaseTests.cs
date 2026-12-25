using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>A delete by prefix takes a document whichever case its rows are stored in.</summary>
public class ProfileScopedRepositoryBaseDocumentCaseTests : ProfileDocumentCaseFixture
{
    [Fact]
    public async Task ADeleteByPrefixTakesTheRowsOfADocumentWhicheverCaseItIsAskedIn_AndNoOtherDocument()
    {
        _context.TherapySettings.AddRange(
            Settings(Uuid + ":Default"), Settings(Uuid + ":Night"), Settings(Upper + ":Weekday"), Settings("other:Default"));
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        (await _repository.DeleteByLegacyIdPrefixAsync(Upper + ":", WriteOrigin.Live)).Should().Be(3);

        (await _context.TherapySettings.AsNoTracking().Select(e => e.LegacyId).ToListAsync()).Should().Equal("other:Default");
    }
}
