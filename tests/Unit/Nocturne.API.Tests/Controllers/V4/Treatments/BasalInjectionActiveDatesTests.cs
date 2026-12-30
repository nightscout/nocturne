using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Devices;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Treatments;

/// <summary>
/// The start and end dates of an insulin are local calendar days, both included, for each way to write an injection.
/// </summary>
[Trait("Category", "Unit")]
public class BasalInjectionActiveDatesTests
{
    private const string LosAngeles = "America/Los_Angeles";
    private const string Auckland = "Pacific/Auckland";

    private static readonly DateOnly TheDay = new(2025, 12, 10);

    private readonly Mock<IBasalInjectionRepository> _injections = new();
    private readonly Mock<IPatientInsulinRepository> _insulins = new();
    private readonly PatientInsulin _insulin = new()
    {
        Id = Guid.NewGuid(),
        Name = "Tresiba",
        Role = InsulinRole.Basal,
    };

    public BasalInjectionActiveDatesTests()
    {
        _insulins.Setup(r => r.GetByIdAsync(_insulin.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_insulin);
        _injections
            .Setup(r => r.CreateAsync(It.IsAny<BasalInjection>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((BasalInjection b, WriteOrigin _, CancellationToken _) => b);
        _injections
            .Setup(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<BasalInjection>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, BasalInjection b, WriteOrigin _, CancellationToken _) => b);
        _injections
            .Setup(r => r.BulkCreateAsync(It.IsAny<IEnumerable<BasalInjection>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<BasalInjection> b, WriteOrigin _, CancellationToken _) => [.. b]);
    }

    public enum Write
    {
        Create,
        Update,
        Bulk,
    }

    public static TheoryData<Write, string, int?, string?, bool> LastDay()
    {
        var cases = new TheoryData<Write, string, int?, string?, bool>();
        foreach (var write in Enum.GetValues<Write>())
        {
            // The offset in the timestamp.
            cases.Add(write, "2025-12-10T20:00:00-08:00", null, null, true);
            cases.Add(write, "2025-12-11T00:00:00-08:00", null, null, false);
            // The offset field, which wins over the timestamp and the zone.
            cases.Add(write, "2025-12-11T04:00:00Z", -480, null, true);
            cases.Add(write, "2025-12-11T08:00:00Z", -480, null, false);
            cases.Add(write, "2025-12-11T13:00:00+09:00", -480, Auckland, true);
            // The zone of the person.
            cases.Add(write, "2025-12-11T07:59:59Z", null, LosAngeles, true);
            cases.Add(write, "2025-12-11T08:00:00Z", null, LosAngeles, false);
            cases.Add(write, "2025-12-10T11:00:00Z", null, Auckland, false);
            // Zero in the offset field is an offset; no zone at all is UTC.
            cases.Add(write, "2025-12-11T04:00:00Z", 0, LosAngeles, false);
            cases.Add(write, "2025-12-10T23:59:59Z", null, null, true);
            cases.Add(write, "2025-12-11T00:00:00Z", null, null, false);
            // An offset no place has counts as none.
            cases.Add(write, "2025-12-11T04:00:00Z", -28800, LosAngeles, true);
            cases.Add(write, "2025-12-10T20:00:00-08:00", int.MinValue, null, true);
        }
        return cases;
    }

    public static TheoryData<Write, string, int?, string?, bool> FirstDay()
    {
        var cases = new TheoryData<Write, string, int?, string?, bool>();
        foreach (var write in Enum.GetValues<Write>())
        {
            cases.Add(write, "2025-12-10T08:00:00+13:00", null, null, true);
            cases.Add(write, "2025-12-09T23:59:59+13:00", null, null, false);
            cases.Add(write, "2025-12-09T19:00:00Z", 780, null, true);
            cases.Add(write, "2025-12-09T10:59:59Z", 780, null, false);
            cases.Add(write, "2025-12-09T11:00:00Z", null, Auckland, true);
            cases.Add(write, "2025-12-09T10:59:59Z", null, Auckland, false);
            cases.Add(write, "2025-12-10T07:59:59Z", null, LosAngeles, false);
            // The first day a date can hold.
            cases.Add(write, "0001-01-01T00:00:01Z", -480, null, false);
            cases.Add(write, "0001-01-01T00:00:01Z", null, LosAngeles, false);
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(LastDay))]
    public Task An_injection_is_taken_through_the_last_local_day_of_its_insulin(
        Write write, string timestamp, int? utcOffset, string? zone, bool taken)
    {
        _insulin.EndDate = TheDay;
        return AssertWriteAsync(write, timestamp, utcOffset, zone, taken);
    }

    [Theory]
    [MemberData(nameof(FirstDay))]
    public Task An_injection_is_taken_from_the_first_local_day_of_its_insulin(
        Write write, string timestamp, int? utcOffset, string? zone, bool taken)
    {
        _insulin.StartDate = TheDay;
        return AssertWriteAsync(write, timestamp, utcOffset, zone, taken);
    }

    [Fact]
    public async Task Bulk_places_each_injection_by_its_own_offset()
    {
        _insulin.EndDate = TheDay;

        var result = await Controller(LosAngeles).CreateBulk(
        [
            Request("2025-12-11T04:00:00Z", null),
            Request("2025-12-11T04:00:00Z", 0),
        ]);

        AssertRefused(result.Result);
    }

    [Theory]
    [InlineData(Write.Create)]
    [InlineData(Write.Bulk)]
    public async Task An_injection_sent_again_keeps_the_stored_snapshot_of_an_insulin_that_was_deleted(Write write)
    {
        var again = Request("2025-12-10T12:00:00Z", null);
        again.PatientInsulinId = Guid.NewGuid();
        var context = new TreatmentInsulinContext { PatientInsulinId = again.PatientInsulinId.Value, InsulinName = "Lantus", Dia = 24 };
        var stored = new BasalInjection { Id = Guid.NewGuid(), Timestamp = new DateTime(2025, 12, 10, 11, 0, 0, DateTimeKind.Utc), InsulinContext = context };
        ActionResult? result;
        if (write == Write.Create)
        {
            again.RecordId = stored.Id;
            again.IsRepeat = true;
            _injections.Setup(r => r.GetByIdAsync(stored.Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
            _injections
                .Setup(r => r.CreateOnceAsync(It.IsAny<BasalInjection>(), true, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((BasalInjection b, bool _, WriteOrigin _, CancellationToken _) => b);
            result = (await Controller(null).Create(again)).Result;
        }
        else
        {
            _injections
                .Setup(r => r.FindUpsertTargetsAsync(It.IsAny<IReadOnlyCollection<BasalInjection>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<BasalInjection> sent, CancellationToken _) => [(sent.Single(), stored)]);
            result = (await Controller(null).CreateBulk([again])).Result;
        }

        var value = result.Should().BeAssignableTo<ObjectResult>().Subject.Value;
        (value as BasalInjection ?? ((BasalInjection[])value!).Single()).InsulinContext.Should().Be(context);
    }

    private async Task AssertWriteAsync(Write write, string timestamp, int? utcOffset, string? zone, bool taken)
    {
        var controller = Controller(zone);
        var request = Request(timestamp, utcOffset);

        var result = write switch
        {
            Write.Create => (await controller.Create(request)).Result,
            Write.Bulk => (await controller.CreateBulk([request])).Result,
            _ => await UpdateAsync(controller, request),
        };

        if (taken)
            result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().BeInRange(200, 201);
        else
            AssertRefused(result);
    }

    private async Task<ActionResult?> UpdateAsync(BasalInjectionController controller, CreateBasalInjectionRequest request)
    {
        var stored = new BasalInjection
        {
            Id = Guid.NewGuid(),
            Timestamp = new DateTime(2025, 11, 1, 12, 0, 0, DateTimeKind.Utc),
            Units = request.Units,
            InsulinContext = TreatmentInsulinContext.From(_insulin),
        };
        _injections.Setup(r => r.GetByIdAsync(stored.Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);

        return (await controller.Update(stored.Id, new UpdateBasalInjectionRequest
        {
            Timestamp = request.Timestamp,
            UtcOffset = request.UtcOffset,
            PatientInsulinId = request.PatientInsulinId,
            Units = request.Units,
        })).Result;
    }

    private static void AssertRefused(ActionResult? result) =>
        result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Be("Referenced insulin was not active at injection time.");

    private CreateBasalInjectionRequest Request(string timestamp, int? utcOffset) => new()
    {
        Timestamp = DateTimeOffset.Parse(timestamp, System.Globalization.CultureInfo.InvariantCulture),
        UtcOffset = utcOffset,
        PatientInsulinId = _insulin.Id,
        Units = 12,
    };

    private BasalInjectionController Controller(string? zone)
    {
        DeviceDateClockResolver clock = zone is null ? DeviceDateClockDoubles.Utc() : DeviceDateClockDoubles.Timeline(zone);
        return new BasalInjectionController(_injections.Object, _insulins.Object, Mock.Of<ISitePlacementRepository>(), clock)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }
}
