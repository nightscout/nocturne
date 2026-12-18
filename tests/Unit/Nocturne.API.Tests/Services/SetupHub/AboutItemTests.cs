using FluentAssertions;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Services.SetupHub.Items;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.SetupHub;

public class AboutItemTests
{
    private static readonly Guid TenantId = Guid.CreateVersion7();

    private readonly NocturneDbContext _db;
    private readonly SetupHubService _service;

    public AboutItemTests()
    {
        _db = TestDbContextFactory.CreateInMemoryContext($"setup_hub_about_{Guid.NewGuid()}");
        _db.TenantId = TenantId;
        _db.Tenants.Add(new TenantEntity { Id = TenantId, Slug = "own", DisplayName = "Own" });
        _db.SaveChanges();
        var factory = new TestNocturneDbContextFactory(_db);
        _service = new SetupHubService(factory, new TenantRepository(factory), new TenantMembershipRepository(factory, AccountLinkRoutes.Off), [new AboutItem(factory)], SetupHubServiceTests.NoGaps());
    }

    private async Task<SetupHubItemState> StateAsync() =>
        (await _service.GetAsync(null, CancellationToken.None)).Items.Single(i => i.Key == SetupHubItemKey.About).State;

    [Fact]
    public async Task IsOpen_WhileTheRecordHoldsOnlyWhatTheCoreWrote()
    {
        _db.PatientRecords.Add(new PatientRecordEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, PreferredName = "Sam", Timezone = "Pacific/Auckland",
        });
        await _db.SaveChangesAsync();

        (await StateAsync()).Should().Be(SetupHubItemState.Open);
    }

    [Theory]
    [InlineData(nameof(PatientRecordEntity.DiabetesType))]
    [InlineData(nameof(PatientRecordEntity.DateOfBirth))]
    [InlineData(nameof(PatientRecordEntity.DiagnosisDate))]
    [InlineData(nameof(PatientRecordEntity.Sex))]
    [InlineData(nameof(PatientRecordEntity.Pronouns))]
    public async Task IsDone_OnceAnyClinicalFieldIsSaved(string field)
    {
        var record = new PatientRecordEntity { Id = Guid.CreateVersion7(), TenantId = TenantId };
        _db.PatientRecords.Add(record);
        await _db.SaveChangesAsync();
        (await StateAsync()).Should().Be(SetupHubItemState.Open);

        switch (field)
        {
            case nameof(PatientRecordEntity.DiabetesType): record.DiabetesType = "Type1"; break;
            case nameof(PatientRecordEntity.DateOfBirth): record.DateOfBirth = new DateOnly(1990, 5, 1); break;
            case nameof(PatientRecordEntity.DiagnosisDate): record.DiagnosisDate = new DateOnly(2020, 1, 1); break;
            case nameof(PatientRecordEntity.Sex): record.Sex = "Female"; break;
            default: record.Pronouns = "they/them"; break;
        }
        await _db.SaveChangesAsync();

        (await StateAsync()).Should().Be(SetupHubItemState.Done);
    }

    [Fact]
    public async Task IsOpen_WhileTheTextFieldsAreBlank()
    {
        _db.PatientRecords.Add(new PatientRecordEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, DiabetesType = "", Sex = "  ", Pronouns = " ",
        });
        await _db.SaveChangesAsync();

        (await StateAsync()).Should().Be(SetupHubItemState.Open);
    }

    [Fact]
    public async Task IsDone_WhenTheOwnerSavesWithEveryFieldLeftEmpty()
    {
        _db.PatientRecords.Add(new PatientRecordEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Sex = " " });
        await _db.SaveChangesAsync();
        (await StateAsync()).Should().Be(SetupHubItemState.Open);

        var status = await _service.ConfirmAboutAsync(null, CancellationToken.None);

        status.Items.Single(i => i.Key == SetupHubItemKey.About).State.Should().Be(SetupHubItemState.Done);
        (await StateAsync()).Should().Be(SetupHubItemState.Done);
    }

    [Fact]
    public async Task Confirming_WithNoPatientRecord_IsRefused()
    {
        var act = () => _service.ConfirmAboutAsync(null, CancellationToken.None);

        await act.Should().ThrowAsync<ConflictRefusedException>().WithMessage("There is no patient record to confirm.");
    }

    [Fact]
    public async Task IsDone_EvenAfterBeingSetAside()
    {
        await _service.SetStateAsync(null, SetupHubItemKey.About, SetupHubItemState.NotForMe, CancellationToken.None);
        _db.PatientRecords.Add(new PatientRecordEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, DiabetesType = "Type2" });
        await _db.SaveChangesAsync();

        (await StateAsync()).Should().Be(SetupHubItemState.Done);
    }
}
