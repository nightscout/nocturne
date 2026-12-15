using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Nocturne.API.Multitenancy;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Identity;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

using Nocturne.Infrastructure.Data.Repositories;

using Nocturne.Core.Contracts.Auth;

namespace Nocturne.API.Tests.Controllers.V4;

/// <summary>
/// Drives <see cref="SetPatientRelationshipRequest"/> and <see cref="SetUnitsAndTimezoneRequest"/>
/// through MVC model binding and validation, which a direct call on the controller skips; see the
/// requests' remarks for the shape MVC needs.
/// </summary>
public class TenantSettingsControllerRequestValidationTests
{
    private const string Route = "/api/v4/tenant-settings/patient-relationship";

    [Fact]
    public async Task AcceptsACaregiverNamingThePatient()
    {
        using var host = BuildHost();

        var response = await host.GetTestClient().PutAsJsonAsync(
            Route, new { relationship = "Caregiver", patientName = "Sam" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<PatientRelationshipDto>())
            .Should().Be(new PatientRelationshipDto(PatientRelationship.Caregiver, "Sam"));
    }

    [Fact]
    public async Task RejectsAnUndefinedRelationship()
    {
        using var host = BuildHost();

        var response = await host.GetTestClient().PutAsJsonAsync(
            Route, new { relationship = 7, patientName = "Sam" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task RejectsANameLongerThan256Characters()
    {
        using var host = BuildHost();

        var response = await host.GetTestClient().PutAsJsonAsync(
            Route, new { relationship = "Caregiver", patientName = new string('a', 300) });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private const string UnitsRoute = "/api/v4/tenant-settings/units-and-timezone";

    [Fact]
    public async Task SavesUnitsAndATimezone()
    {
        using var host = BuildHost();

        var response = await host.GetTestClient().PutAsJsonAsync(
            UnitsRoute, new { glucoseUnits = "mmol", timezone = "Australia/Sydney" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<UnitsAndTimezoneDto>())
            .Should().Be(new UnitsAndTimezoneDto("mmol", "Australia/Sydney"));
    }

    public static TheoryData<object> RefusedUnitsRequests => new()
    {
        new { glucoseUnits = "mmol/L", timezone = "Australia/Sydney" },
        new { glucoseUnits = "MG/DL", timezone = "Australia/Sydney" },
        new { timezone = "Australia/Sydney" },
        new { glucoseUnits = "mmol" },
        new { glucoseUnits = "mmol", timezone = new string('a', 65) },
        new { glucoseUnits = "mmol", timezone = "Middle/Earth" },
    };

    [Fact]
    public async Task AnUnknownTimezone_IsQuotedInTheRefusal()
    {
        using var host = BuildHost();

        var response = await host.GetTestClient().PutAsJsonAsync(
            UnitsRoute, new { glucoseUnits = "mmol", timezone = "Middle/Earth" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("'Middle/Earth' is not a known timezone.");
    }

    [Fact]
    public async Task AnUnknownTimezoneWithALineBreak_IsQuotedOnOneLine()
    {
        using var host = BuildHost();

        var response = await host.GetTestClient().PutAsJsonAsync(
            UnitsRoute, new { glucoseUnits = "mmol", timezone = "Middle\nEarth" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("'Middle Earth' is not a known timezone.");
    }

    [Fact]
    public async Task ALongTimezone_IsRefusedForItsLength()
    {
        using var host = BuildHost();
        var timezone = new string('a', 500);

        var response = await host.GetTestClient().PutAsJsonAsync(
            UnitsRoute, new { glucoseUnits = "mmol", timezone });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(new string('a', 65));
    }

    [Fact]
    public async Task StoresTheIanaIdForATimezoneGivenInAnotherForm()
    {
        var units = new Mock<IUnitsAndTimezoneService>();
        using var host = BuildHost(units: units);

        var response = await host.GetTestClient().PutAsJsonAsync(
            UnitsRoute, new { glucoseUnits = "mmol", timezone = "ETC/GMT-2" });

        response.IsSuccessStatusCode.Should().BeTrue();
        units.Verify(u => u.SetAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), "mmol", "Etc/GMT-2", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task BindsTheLocaleAndNightscoutQueryOnTheRead()
    {
        var units = new Mock<IUnitsAndTimezoneService>();
        units.Setup(u => u.GetAsync(It.IsAny<Guid>(), "sv-SE", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UnitsAndTimezoneDto("mmol", "Europe/Stockholm"));
        using var host = BuildHost(units: units);

        var answer = await host.GetTestClient().GetFromJsonAsync<UnitsAndTimezoneDto>(
            UnitsRoute + "?locale=sv-SE&fromNightscout=true");

        answer.Should().Be(new UnitsAndTimezoneDto("mmol", "Europe/Stockholm"));
    }

    [Fact]
    public async Task RefusesAnAdministratorWhoIsNotTheOwner()
    {
        var units = new Mock<IUnitsAndTimezoneService>(MockBehavior.Strict);
        using var host = BuildHost(scopes: [Scope.TenantSettings, Scope.TherapyReadWrite], units: units);
        var client = host.GetTestClient();

        (await client.PutAsJsonAsync(UnitsRoute, new { glucoseUnits = "mmol", timezone = "Australia/Sydney" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(UnitsRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RefusesTheDemoAccount()
    {
        var units = new Mock<IUnitsAndTimezoneService>(MockBehavior.Strict);
        using var host = BuildHost(demoSubject: true, units: units);

        var response = await host.GetTestClient().PutAsJsonAsync(
            UnitsRoute, new { glucoseUnits = "mmol", timezone = "Australia/Sydney" });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [MemberData(nameof(RefusedUnitsRequests))]
    public async Task RefusesUnitsOrATimezoneItDoesNotKnow(object body)
    {
        using var host = BuildHost();

        var response = await host.GetTestClient().PutAsJsonAsync(UnitsRoute, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static IHost BuildHost(
        string[]? scopes = null, bool demoSubject = false, Mock<IUnitsAndTimezoneService>? units = null)
    {
        var tenantId = Guid.CreateVersion7();
        var answer = (PatientRelationship?)null;
        var record = new PatientRecord();

        var tenants = new Mock<ITenantService>();
        tenants.Setup(t => t.SetPatientRelationshipAsync(tenantId, It.IsAny<PatientRelationship>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, PatientRelationship, Guid?, CancellationToken>((_, value, _, _) => answer = value)
            .Returns(Task.CompletedTask);
        tenants.Setup(t => t.GetPatientRelationshipAsync(tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => answer);

        var records = new Mock<IPatientRecordRepository>();
        records.Setup(r => r.GetOrCreateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(record);
        records.Setup(r => r.UpdateAsync(record, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(record);
        records.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => record);

        var subjectId = Guid.CreateVersion7();
        var database = Guid.NewGuid().ToString();
        using (var seed = new NocturneDbContext(
            new DbContextOptionsBuilder<NocturneDbContext>().UseInMemoryDatabase(database).Options))
        {
            seed.Subjects.Add(new SubjectEntity { Id = subjectId, Name = "Owner", IsDemoSubject = demoSubject });
            seed.SaveChanges();
        }
        if (units is null)
        {
            units = new Mock<IUnitsAndTimezoneService>();
            units.Setup(u => u.SetAsync(tenantId, subjectId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, Guid _, string glucoseUnits, string timezone, CancellationToken _) =>
                    new UnitsAndTimezoneDto(glucoseUnits, timezone));
        }

        var accessor = SettableTenantAccessor.Resolved(tenantId);

        return ControllerPipelineHost.For(
            new TenantSettingsController(
                tenants.Object, accessor, records.Object, units.Object, Mock.Of<IPlatformPolicyRepository>(),
                Microsoft.Extensions.Options.Options.Create(new BaseDomainOptions())),
            services =>
            {
                services.AddDbContextFactory<NocturneDbContext>(o => o.UseInMemoryDatabase(database));
                services.AddSingleton<INocturneDbContextFactory>(sp =>
                    sp.GetRequiredService<IDbContextFactory<NocturneDbContext>>().AsNocturneFactory());
                services.AddTransient<ISubjectRepository, SubjectRepository>();
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton(AccountLinkRoutes.Off);
            },
            scopes: new HashSet<string>(scopes ?? [Scope.FullAccess]),
            subjectId: subjectId);
    }
}
