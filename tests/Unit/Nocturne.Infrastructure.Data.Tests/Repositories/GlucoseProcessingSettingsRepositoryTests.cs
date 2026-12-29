using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public sealed class GlucoseProcessingSettingsRepositoryTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test");
    private readonly Mock<ILogger<GlucoseProcessingSettingsRepository>> _logger = new();
    private readonly GlucoseProcessingSettingsRepository _repository;

    public GlucoseProcessingSettingsRepositoryTests() =>
        _repository = new GlucoseProcessingSettingsRepository(new SuppliedContextFactory(_db.CreateContext), _logger.Object);

    public void Dispose() => _db.Dispose();

    private static GlucoseProcessingSourceDefault Rule(string match) =>
        new() { Match = match, Field = "app", Processing = GlucoseProcessing.Unsmoothed };

    [Fact]
    public async Task NothingSaved_IsUnset()
    {
        (await _repository.GetAsync()).Should().Be(GlucoseProcessingSettings.Unset);
    }

    [Fact]
    public async Task EachSaveLeavesTheOtherValueAndTheTenantKeepsOneRow()
    {
        await _repository.SaveSourceDefaultsAsync([Rule("Juggluco"), Rule("xDrip")]);
        await _repository.SavePreferredAsync(GlucoseProcessing.Smoothed);

        var settings = await _repository.GetAsync();
        settings.Preferred.Should().Be(GlucoseProcessing.Smoothed);
        settings.SourceDefaults.Should().BeEquivalentTo([Rule("Juggluco"), Rule("xDrip")], o => o.WithStrictOrdering());

        await _repository.SaveSourceDefaultsAsync([]);
        (await _repository.GetAsync()).Preferred.Should().Be(GlucoseProcessing.Smoothed);
        await _repository.SavePreferredAsync(null);
        settings = await _repository.GetAsync();
        settings.Preferred.Should().BeNull();
        settings.SourceDefaults.Should().BeEmpty();
        VerifyWarnings(Times.Never());

        await using var db = _db.CreateContext();
        (await db.GlucoseProcessingSettings.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("""{"match":"xDrip"}""")]
    [InlineData("5")]
    [InlineData("""[{"match":"xDrip"}]""")]
    [InlineData("""[{"match":"xDrip","field":"app","processing":"Other"}]""")]
    public async Task RulesThatCannotBeRead_AreUnsetWithAWarning(string stored)
    {
        await StoreAsync(stored);

        (await _repository.GetAsync()).SourceDefaults.Should().BeEmpty();

        VerifyWarnings(Times.Once());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"match":"Juggluco","field":"app","processing":5}""")]
    [InlineData("""{"match":"Juggluco","field":"app","processing":"5"}""")]
    [InlineData("""{"match":null,"field":"app","processing":"Smoothed"}""")]
    [InlineData("""{"match":"Juggluco","field":null,"processing":"Smoothed"}""")]
    public async Task ARuleThatMatchesNothingReal_IsLeftOutAndTheRestAreRead(string rule)
    {
        await StoreAsync($$"""[{{rule}},{"match":"xDrip","field":"app","processing":"Unsmoothed"}]""");

        (await _repository.GetAsync()).SourceDefaults.Should().BeEquivalentTo([Rule("xDrip")]);

        VerifyWarnings(Times.Once());
    }

    [Theory]
    [InlineData(100)]
    [InlineData(5000)]
    public async Task TheFirstHundredRulesApply(int stored)
    {
        await _repository.SaveSourceDefaultsAsync([.. Enumerable.Range(0, stored).Select(i => Rule($"app-{i}"))]);

        (await _repository.GetAsync()).SourceDefaults.Select(rule => rule.Match)
            .Should().Equal(Enumerable.Range(0, 100).Select(i => $"app-{i}"));

        VerifyWarnings(stored > 100 ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("Unsmoothed", GlucoseProcessing.Unsmoothed)]
    [InlineData("5", null)]
    public async Task APreferenceThatNamesNoProcessing_IsUnset(string stored, GlucoseProcessing? expected)
    {
        await StoreAsync("[]", stored);

        (await _repository.GetAsync()).Preferred.Should().Be(expected);
    }

    private async Task StoreAsync(string rules, string? preferred = null)
    {
        await using var db = _db.CreateContext();
        db.GlucoseProcessingSettings.Add(new GlucoseProcessingSettingsEntity
        {
            TenantId = TenantId,
            SourceDefaults = rules,
            PreferredProcessing = preferred,
        });
        await db.SaveChangesAsync();
    }

    private void VerifyWarnings(Times times) =>
        _logger.Verify(
            x => x.Log(
                LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);
}
