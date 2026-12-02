using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Admin;
using Nocturne.API.Services.Demo;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Demo;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Tests.Controllers.V4.Admin;

/// <summary>
/// The demo seed endpoint stores the days to seed and requests <see cref="DemoSampleSeedJob"/> for the host or the
/// clinic person it names, and the status endpoint reads that job's row.
/// </summary>
[Trait("Category", "Unit")]
public class DemoAdminSeedTests
{
    private static readonly Guid HostId = Guid.Parse("00000000-0000-0000-0000-0000000000de");
    private static readonly Guid PersonId = Guid.Parse("00000000-0000-0000-0000-0000000000df");
    private static readonly DemoClinicPerson Person = DemoClinic.People[0];

    private readonly Mock<ITenantRepository> _tenants = new();
    private readonly Mock<IJobLedger> _ledger = new();

    public DemoAdminSeedTests()
    {
        _tenants.Setup(t => t.FindDemoTenantAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Record(HostId, "demo", DemoTenantKind.Host));
        _tenants.Setup(t => t.FindBySlugAsync(DemoClinic.SlugOf("demo", Person), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Record(PersonId, DemoClinic.SlugOf("demo", Person), DemoTenantKind.Person));
        _tenants.Setup(t => t.UpdateAsync(It.IsAny<Guid>(), It.IsAny<TenantEdit>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    private DemoAdminController Controller() =>
        new(Mock.Of<ITenantService>(), null!, _tenants.Object, Mock.Of<IDemoDataPurge>());

    private static TenantRecord Record(Guid id, string slug, string kind) =>
        new(
            id, slug, slug, true, true, false, false, null, null, null, null, null, null, null, null,
            null, null, null, DateTime.UtcNow, DateTime.UtcNow,
            new DemoTenantConfig(null, null, "open", 90, 5, 0, kind));

    private void RowIs(Guid tenant, JobLedgerEntry? row) =>
        _ledger.Setup(l => l.FindAsync(DemoSampleSeedJob.JobName, tenant, It.IsAny<CancellationToken>())).ReturnsAsync(row);

    private static JobLedgerEntry Row(Guid tenant, DateTimeOffset? nextDueAt, int attempts = 0, string? error = null,
        DateTimeOffset? completedAt = null) =>
        new(Guid.NewGuid(), DemoSampleSeedJob.JobName, tenant, null, completedAt, nextDueAt, null, null, attempts, error);

    [Fact]
    public async Task A_host_seed_stores_its_days_and_requests_the_job()
    {
        RowIs(HostId, Row(HostId, DateTimeOffset.UtcNow));

        var result = await Controller().SeedExtras(new DemoSeedExtrasDto(Days: 365), _ledger.Object, CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>().Which.Value.Should().BeEquivalentTo(
            new DemoSeedStatusDto(Pending: true, GaveUp: false, Attempts: 0, LastError: null, LastCompletedAt: null));
        _tenants.Verify(t => t.UpdateAsync(
            HostId, It.Is<TenantEdit>(e => e.DemoConfig!.BackfillDays == 365), It.IsAny<CancellationToken>()));
        _ledger.Verify(l => l.RequestAsync(DemoSampleSeedJob.JobName, HostId, It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(366, 365)]
    [InlineData(10_000, 365)]
    public async Task A_seed_stores_its_days_held_to_what_the_seeder_writes(int requested, int stored)
    {
        RowIs(HostId, Row(HostId, DateTimeOffset.UtcNow));

        await Controller().SeedExtras(new DemoSeedExtrasDto(Days: requested), _ledger.Object, CancellationToken.None);

        _tenants.Verify(t => t.UpdateAsync(
            HostId, It.Is<TenantEdit>(e => e.DemoConfig!.BackfillDays == stored), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_person_seed_requests_the_job_for_that_persons_tenant()
    {
        RowIs(PersonId, Row(PersonId, DateTimeOffset.UtcNow));

        var result = await Controller().SeedExtras(
            new DemoSeedExtrasDto(Days: DemoClinic.PersonBackfillDays, Person: Person.Key), _ledger.Object, CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
        _tenants.Verify(t => t.UpdateAsync(
            PersonId, It.Is<TenantEdit>(e => e.DemoConfig!.BackfillDays == DemoClinic.PersonBackfillDays),
            It.IsAny<CancellationToken>()));
        _ledger.Verify(l => l.RequestAsync(DemoSampleSeedJob.JobName, PersonId, It.IsAny<CancellationToken>()));
        _ledger.Verify(l => l.RequestAsync(It.IsAny<string>(), HostId, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_seed_of_no_known_person_is_not_found_and_requests_nothing()
    {
        var result = await Controller().SeedExtras(
            new DemoSeedExtrasDto(Person: "nobody"), _ledger.Object, CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        _ledger.VerifyNoOtherCalls();
        _tenants.Verify(t => t.UpdateAsync(It.IsAny<Guid>(), It.IsAny<TenantEdit>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_seed_of_a_person_whose_slug_names_no_demo_person_is_not_found()
    {
        _tenants.Setup(t => t.FindBySlugAsync(DemoClinic.SlugOf("demo", Person), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Record(PersonId, DemoClinic.SlugOf("demo", Person), DemoTenantKind.Host));

        var result = await Controller().SeedExtras(
            new DemoSeedExtrasDto(Person: Person.Key), _ledger.Object, CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        _ledger.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task The_status_of_a_finished_seed_is_not_pending()
    {
        var completed = DateTimeOffset.UtcNow;
        RowIs(HostId, Row(HostId, nextDueAt: null, completedAt: completed));

        var result = await Controller().SeedStatus(person: null, _ledger.Object, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeEquivalentTo(
            new DemoSeedStatusDto(Pending: false, GaveUp: false, Attempts: 0, LastError: null, LastCompletedAt: completed));
    }

    [Fact]
    public async Task The_status_of_a_failing_seed_carries_its_attempts_and_error()
    {
        RowIs(PersonId, Row(PersonId, DateTimeOffset.UtcNow, attempts: 2, error: "boom"));

        var result = await Controller().SeedStatus(Person.Key, _ledger.Object, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeEquivalentTo(
            new DemoSeedStatusDto(Pending: true, GaveUp: false, Attempts: 2, LastError: "boom", LastCompletedAt: null));
    }

    [Fact]
    public async Task The_status_of_a_given_up_seed_says_so_with_its_last_error_whatever_finished_before_it()
    {
        var earlier = DateTimeOffset.UtcNow.AddDays(-1);
        RowIs(PersonId, Row(PersonId, nextDueAt: null, attempts: DemoClinic.SeedAttempts, error: "boom", completedAt: earlier));

        var result = await Controller().SeedStatus(Person.Key, _ledger.Object, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeEquivalentTo(
            new DemoSeedStatusDto(Pending: false, GaveUp: true, Attempts: DemoClinic.SeedAttempts, LastError: "boom", LastCompletedAt: earlier));
    }

    [Fact]
    public async Task The_status_of_a_given_up_seed_requested_again_is_pending()
    {
        RowIs(HostId, Row(HostId, DateTimeOffset.UtcNow, attempts: DemoClinic.SeedAttempts, error: "boom"));

        var result = await Controller().SeedStatus(person: null, _ledger.Object, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeEquivalentTo(
            new DemoSeedStatusDto(Pending: true, GaveUp: false, Attempts: DemoClinic.SeedAttempts, LastError: "boom", LastCompletedAt: null));
    }

    [Fact]
    public async Task The_status_with_no_demo_host_is_not_found()
    {
        _tenants.Setup(t => t.FindDemoTenantAsync(It.IsAny<CancellationToken>())).ReturnsAsync((TenantRecord?)null);

        var result = await Controller().SeedStatus(person: null, _ledger.Object, CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
    }
}
