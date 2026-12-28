using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Controllers.V4.Glucose;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Base;

/// <summary>An edit keeps the parts of a stored record that its request has no field for.</summary>
[Trait("Category", "Unit")]
public class V4CrudUpdateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ANote_KeepsItsGroupAndWhatItsUploaderSent()
    {
        var stored = Stored(new Note { Text = "old" });

        var updated = await UpdateAsync<Note, UpsertNoteRequest, INoteRepository>(
            repo => new NoteController(repo, Mock.Of<INoteAuthors>()), stored, new UpsertNoteRequest { Timestamp = T0, Text = "new" });

        updated.Text.Should().Be("new");
        KeepsItsOrigin(updated, stored);
    }

    [Fact]
    public async Task ABGCheck_KeepsItsGroupAndWhatItsUploaderSent()
    {
        var stored = Stored(new BGCheck { Glucose = 120 });

        var updated = await UpdateAsync<BGCheck, UpsertBGCheckRequest, IBGCheckRepository>(
            repo => new BGCheckController(repo), stored, new UpsertBGCheckRequest { Timestamp = T0, Glucose = 130 });

        updated.Glucose.Should().Be(130);
        KeepsItsOrigin(updated, stored);
    }

    private static T Stored<T>(T record) where T : V4RecordBase
    {
        record.Id = Guid.CreateVersion7();
        record.Timestamp = T0.UtcDateTime;
        record.CorrelationId = Guid.CreateVersion7();
        record.LegacyId = "uploaded";
        record.AdditionalProperties = new() { ["pumpId"] = 123L };
        return record;
    }

    private static void KeepsItsOrigin(V4RecordBase updated, V4RecordBase stored)
    {
        updated.CorrelationId.Should().Be(stored.CorrelationId);
        updated.LegacyId.Should().Be("uploaded");
        updated.AdditionalProperties.Should().Contain("pumpId", 123L);
    }

    private static async Task<TModel> UpdateAsync<TModel, TRequest, TRepository>(
        Func<TRepository, V4CrudControllerBase<TModel, TRequest, TRequest, TRepository>> controllerOver, TModel stored, TRequest request)
        where TModel : class, IV4Record
        where TRequest : class, IBulkUpsertRequest
        where TRepository : class, IV4Repository<TModel>, IBulkCreateRepository<TModel>
    {
        var repo = new Mock<TRepository>();
        repo.Setup(r => r.GetByIdAsync(stored.Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        repo.Setup(r => r.UpdateAsync(stored.Id, It.IsAny<TModel>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, TModel model, WriteOrigin _, CancellationToken _) => model);

        var controller = RegisteredValidators.On(controllerOver(repo.Object));
        controller.HttpContext.RequestServices = RegisteredValidators.With(services => services.AddSingleton(AnnouncingTreatments.Service));

        var result = await controller.Update(stored.Id, request);

        return result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<TModel>().Subject;
    }
}
