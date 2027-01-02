using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Controllers.V4.Glucose;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Base;

/// <summary>An update keeps what is stored now in the fields its sender did not change.</summary>
[Trait("Category", "Unit")]
public class UnchangedFieldsTests
{
    private const BindingFlags Protected = BindingFlags.NonPublic | BindingFlags.Instance;

    private static readonly DateTimeOffset T0 = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The request fields whose absence leaves what is stored, and those an update does not read.</summary>
    private static readonly string[] LeftOut =
    [
        nameof(UpdateBolusRequest.PatientDeviceId), nameof(UpdateBolusRequest.CorrelationId), nameof(UpdateBolusRequest.Automatic),
        nameof(UpdateBolusRequest.ImmediateInsulin), nameof(UpdateBolusRequest.Unchanged), nameof(UpsertDeviceEventRequest.Site),
        nameof(UpsertNoteRequest.SyncIdentifier), nameof(UpsertNoteRequest.RecordId), nameof(UpsertNoteRequest.IsRepeat),
    ];

    public static TheoryData<Type> Controllers => [.. typeof(BolusController).Assembly.GetTypes()
        .Where(t => t is { IsAbstract: false, BaseType.IsGenericType: true }
            && t.BaseType.GetGenericTypeDefinition() == typeof(V4CrudControllerBase<,,,>)
            && typeof(IStatesUnchanged).IsAssignableFrom(t.BaseType.GetGenericArguments()[2]))];

    /// <summary>A field added to a request is lost here until the controller reads it from the stored record too.</summary>
    [Theory]
    [MemberData(nameof(Controllers))]
    public void ARecord_WithEveryFieldUnchanged_StaysAsItIs(Type controllerType)
    {
        var controller = RuntimeHelpers.GetUninitializedObject(controllerType);
        var recordType = controllerType.BaseType!.GetGenericArguments()[0];
        var stored = (V4RecordBase)Filled(recordType);

        var request = controllerType.GetMethod("StoredAsRequest", Protected)!.Invoke(controller, [stored])!;
        var updated = controllerType.GetMethod("MapUpdateToModel", Protected)!.Invoke(controller, [stored.Id, request, stored]);

        foreach (var field in request.GetType().GetProperties())
        {
            if (LeftOut.Contains(field.Name))
                field.GetValue(request).Should().Match(value => value == null || value.Equals(false), field.Name);
            else if (field.Name == nameof(UpdateBolusRequest.PatientInsulinId))
                field.GetValue(request).Should().Be(((TreatmentInsulinContext)recordType.GetProperty(nameof(Bolus.InsulinContext))!.GetValue(stored)!).PatientInsulinId);
            else
                recordType.GetProperty(field.Name)!.GetValue(updated).Should().NotBeNull(field.Name).And
                    .Be(recordType.GetProperty(field.Name)!.GetValue(stored), field.Name);
        }
    }

    [Fact]
    public async Task ACorrectedDose_StaysWhenAFormOpenedBeforeItMovesTheTime()
    {
        var stored = new Bolus { Id = Guid.CreateVersion7(), Timestamp = T0.UtcDateTime, Insulin = 3.2, Device = "pump" };

        var updated = await UpdatedAsync(stored, new UpdateBolusRequest
        {
            Timestamp = T0.AddMinutes(5),
            Insulin = 5,
            Unchanged = ["insulin", "device"],
        });

        (updated.Timestamp, updated.Insulin, updated.Device).Should().Be((T0.AddMinutes(5).UtcDateTime, 3.2, "pump"));
    }

    [Fact]
    public async Task ARequestThatNamesNothing_ReplacesTheRecord()
    {
        var stored = new Bolus { Id = Guid.CreateVersion7(), Timestamp = T0.UtcDateTime, Insulin = 3.2, Device = "pump" };

        foreach (var unchanged in new List<string>?[] { null, [] })
        {
            var updated = await UpdatedAsync(stored, new UpdateBolusRequest { Timestamp = T0, Insulin = 5, Unchanged = unchanged });

            (updated.Insulin, updated.Device).Should().Be((5, null));
        }
    }

    /// <summary>A number the person typed in one unit is not stored under the unit another writer gave since.</summary>
    [Fact]
    public async Task AGlucoseValueThePersonChanged_KeepsTheUnitTheySawItIn()
    {
        var stored = new BGCheck { Id = Guid.CreateVersion7(), Timestamp = T0.UtcDateTime, Glucose = 7, Units = GlucoseUnit.Mmol };
        var repository = Repository<IBGCheckRepository, BGCheck>(stored);

        await On(new BGCheckController(repository.Object)).Update(stored.Id, new UpsertBGCheckRequest
        {
            Timestamp = T0,
            Glucose = 130,
            Units = GlucoseUnit.MgDl,
            Unchanged = ["units"],
        });

        repository.Verify(r => r.UpdateAsync(
            stored.Id, It.Is<BGCheck>(c => c.Glucose == 130 && c.Units == GlucoseUnit.MgDl), WriteOrigin.Live, It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData("insulinn")]
    [InlineData("unchanged")]
    public async Task AFieldTheRequestDoesNotHave_IsRefused(string name)
    {
        var stored = new Bolus { Id = Guid.CreateVersion7(), Timestamp = T0.UtcDateTime, Insulin = 3.2 };
        var repository = Repository<IBolusRepository, Bolus>(stored);

        var answer = await Boluses(repository).Update(
            stored.Id, new UpdateBolusRequest { Timestamp = T0, Insulin = 5, Unchanged = [name] });

        answer.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        NothingWritten(repository);
    }

    /// <summary>The part given at once was entered for a dose that is smaller now.</summary>
    [Fact]
    public async Task AChangeThatDoesNotFitTheCorrectedRecord_IsRefused()
    {
        var stored = new Bolus { Id = Guid.CreateVersion7(), Timestamp = T0.UtcDateTime, Insulin = 2, BolusType = Nocturne.Core.Models.V4.BolusType.Dual };
        var repository = Repository<IBolusRepository, Bolus>(stored);

        var answer = await Boluses(repository).Update(
            stored.Id, new UpdateBolusRequest { Timestamp = T0, Insulin = 5, ImmediateInsulin = 4, Unchanged = ["insulin"] });

        answer.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        NothingWritten(repository);
    }

    private static void NothingWritten(Mock<IBolusRepository> repository) => repository.Verify(
        r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<Bolus>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);

    private static async Task<Bolus> UpdatedAsync(Bolus stored, UpdateBolusRequest request)
    {
        var answer = await Boluses(Repository<IBolusRepository, Bolus>(stored)).Update(stored.Id, request);
        return answer.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<Bolus>().Subject;
    }

    private static BolusController Boluses(Mock<IBolusRepository> repository) => On(new BolusController(
        repository.Object, Mock.Of<IPatientInsulinRepository>(), Mock.Of<IPatientDeviceRepository>(), Mock.Of<IPatientDeviceStamper>()));

    private static TController On<TController>(TController controller) where TController : ControllerBase
    {
        RegisteredValidators.On(controller);
        controller.HttpContext.RequestServices = RegisteredValidators.With(services => services.AddSingleton(AnnouncingTreatments.Service));
        return controller;
    }

    private static Mock<TRepository> Repository<TRepository, TModel>(TModel stored)
        where TRepository : class, IV4Repository<TModel> where TModel : class, IV4Record
    {
        var repository = new Mock<TRepository>();
        repository.Setup(r => r.GetByIdAsync(stored.Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        repository.Setup(r => r.UpdateAsync(stored.Id, It.IsAny<TModel>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, TModel model, WriteOrigin _, CancellationToken _) => model);
        return repository;
    }

    private static object Filled(Type type)
    {
        var record = Activator.CreateInstance(type)!;
        var number = 1;
        foreach (var property in type.GetProperties().Where(p => p.CanWrite))
        {
            var kind = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            object? value = kind switch
            {
                _ when kind == typeof(string) => $"text {number}",
                _ when kind == typeof(Guid) => Guid.CreateVersion7(),
                _ when kind == typeof(DateTime) => T0.UtcDateTime.AddMinutes(number),
                _ when kind == typeof(bool) => true,
                _ when kind == typeof(int) => number,
                _ when kind == typeof(double) => number + 0.5,
                _ when kind.IsEnum => Enum.GetValues(kind).GetValue(Enum.GetValues(kind).Length - 1),
                _ when kind == typeof(Dictionary<string, object?>) => new Dictionary<string, object?> { ["pumpId"] = 123L },
                _ when kind == typeof(TreatmentInsulinContext) => new TreatmentInsulinContext
                {
                    PatientInsulinId = Guid.CreateVersion7(),
                    InsulinName = "Fiasp",
                    Dia = 5,
                    Peak = 55,
                    Curve = "ultra-rapid",
                    Concentration = 100,
                },
                _ => null,
            };
            number++;
            if (value is not null)
                property.SetValue(record, value);
        }

        return record;
    }
}
