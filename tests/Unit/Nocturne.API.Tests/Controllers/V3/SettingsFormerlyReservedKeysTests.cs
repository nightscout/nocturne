using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V3;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// Nocturne keeps its own settings in their own tables, so the v3 settings collection reserves no
/// key, as Nightscout's does not: a document under a prefix Nocturne once used for itself is an
/// ordinary document.
/// </summary>
[Trait("Category", "Unit")]
public class SettingsFormerlyReservedKeysTests : IDisposable
{
    private readonly NocturneDbContext _context;
    private readonly SettingsRepository _repository;
    private readonly SettingsController _controller;

    public SettingsFormerlyReservedKeysTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext($"v3_settings_former_keys_{Guid.NewGuid()}");
        _context.TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        _repository = new SettingsRepository(_context.AsFactory());
        _controller = new SettingsController(
            _repository,
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<SettingsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("ui:settings:notifications:alarms")]
    [InlineData("connectors:myfitnesspal:matching-settings")]
    [InlineData("sample-data:timeline")]
    [InlineData("glucoseProcessingSourceDefaults")]
    public async Task APutUnderAKeyNocturneOnceKeptForItself_StoresAnOrdinaryDocument(string key)
    {
        var body = JsonDocument.Parse("""{"date":1764720000000,"app":"AAPS","value":"from aaps"}""").RootElement.Clone();

        var put = await _controller.UpdateSettings(key, body);

        put.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status201Created);

        var read = await _controller.GetSettingsById(key);
        read.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status200OK);
        (await _repository.GetSettingsAsync()).Select(s => s.Key).Should().Equal(key);
        (await _repository.CountSettingsAsync()).Should().Be(1);
    }
}
