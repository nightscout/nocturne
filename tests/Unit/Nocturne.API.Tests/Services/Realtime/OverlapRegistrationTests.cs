using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Realtime;

/// <summary>Which writes find each other's notes in the app as it is registered.</summary>
[Trait("Category", "Unit")]
public sealed class OverlapRegistrationTests : IDisposable
{
    private readonly Mock<INocturneDbContextFactory> _contexts = new();
    private readonly ServiceProvider _app;

    public OverlapRegistrationTests()
    {
        _contexts.Setup(c => c.CreateAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new DbUpdateException());
        _app = new ServiceCollection()
            .AddLogging()
            .AddRealTimeAndNotifications(new ConfigurationBuilder().Build())
            .AddScoped<ITenantAccessor>(_ => SettableTenantAccessor.Resolved())
            .AddSingleton(_contexts.Object)
            .BuildServiceProvider();
    }

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task A_large_upload_of_readings_leaves_the_note_of_a_treatment()
    {
        await using var overtaken = _app.CreateAsyncScope();
        await using var dosing = _app.CreateAsyncScope();
        await using var uploading = _app.CreateAsyncScope();
        var dose = Guid.CreateVersion7();
        var writes = overtaken.ServiceProvider.GetRequiredService<OverlappingWrites>();
        var since = writes.Start;
        dosing.ServiceProvider.GetRequiredService<OverlappingWrites>().Note([dose]);

        foreach (var type in (Type[])[typeof(SensorGlucose), typeof(MeterGlucose), typeof(Calibration), typeof(ApsSnapshot), typeof(PumpSnapshot), typeof(UploaderSnapshot)])
            await SendAsync(uploading, type, [.. Enumerable.Range(0, RecentWrites.NotesPerTenant + 1).Select(_ => Guid.CreateVersion7())]);

        writes.TakeMoved([dose], ref since).Should().Equal(dose);
    }

    [Theory]
    [InlineData(typeof(SensorGlucose))]
    [InlineData(typeof(Bolus))]
    public async Task Two_requests_that_write_one_record_find_each_other(Type type)
    {
        await using var first = _app.CreateAsyncScope();
        await using var second = _app.CreateAsyncScope();
        var row = Guid.CreateVersion7();
        first.ServiceProvider.GetRequiredService<StoredRecordCorrections>();

        await SendAsync(second, type, [row]);
        _contexts.Verify(c => c.CreateAsync(It.IsAny<CancellationToken>()), Times.Never);
        await SendAsync(first, type, [row]);

        _contexts.Verify(c => c.CreateAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    private static Task SendAsync(AsyncServiceScope request, Type type, Guid[] rows) =>
        request.ServiceProvider.GetRequiredService<StoredRecordCorrections>().SendAsync(type, rows, () => Task.CompletedTask, (_, _) => Task.CompletedTask);
}
