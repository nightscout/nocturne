using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>The one read of treatment records the Treatment Log and the <c>treatments</c> dataset share.</summary>
public class TreatmentRecordsReaderTests
{
    private static readonly DateTime From = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = From.AddDays(1);

    [Fact]
    public async Task A_kind_is_read_only_when_asked_for_and_allowed_and_no_other_repository_is_resolved()
    {
        var boluses = new Mock<IBolusRepository>();
        boluses.Setup(r => r.GetAsync(From, To, null, null, TreatmentRecordsReader.RecordLimit, 0, true, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Bolus { Insulin = 3 }]);
        var services = new ServiceCollection().AddSingleton(boluses.Object).BuildServiceProvider();

        var read = await new TreatmentRecordsReader(services).ReadAsync(
            [TreatmentRecordKind.Bolus, TreatmentRecordKind.BgCheck, TreatmentRecordKind.DeviceEvent],
            new HashSet<string> { Scope.TreatmentsRead }, From, To, CancellationToken.None);

        read.Read.Should().BeEquivalentTo([TreatmentRecordKind.Bolus], "BG checks need glucose.read and device events devices.read");
        read.Boluses.Should().ContainSingle().Which.Insulin.Should().Be(3);
        read.BgChecks.Should().BeEmpty();
        read.DeviceEvents.Should().BeEmpty();
        read.Limited.Should().BeEmpty();
    }

    [Fact]
    public async Task A_kind_whose_read_reaches_the_limit_is_named_as_limited()
    {
        var notes = new Mock<INoteRepository>();
        notes.Setup(r => r.GetAsync(From, To, null, null, TreatmentRecordsReader.RecordLimit, 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. Enumerable.Range(0, TreatmentRecordsReader.RecordLimit).Select(i => new Note { Text = $"n{i}" })]);
        var services = new ServiceCollection().AddSingleton(notes.Object).BuildServiceProvider();

        var read = await new TreatmentRecordsReader(services).ReadAsync(
            [TreatmentRecordKind.Note], new HashSet<string> { Scope.TreatmentsRead }, From, To, CancellationToken.None);

        read.Limited.Should().BeEquivalentTo([TreatmentRecordKind.Note]);
    }

    [Theory]
    [InlineData(TreatmentRecordKind.Bolus, Scope.TreatmentsRead)]
    [InlineData(TreatmentRecordKind.BgCheck, Scope.GlucoseRead)]
    [InlineData(TreatmentRecordKind.DeviceEvent, Scope.DevicesRead)]
    [InlineData(TreatmentRecordKind.Override, Scope.TreatmentsRead)]
    public void Each_kind_needs_the_scope_of_its_list_route(TreatmentRecordKind kind, string scope) =>
        TreatmentRecordsReader.ScopeOf(kind).Should().Be(scope);
}
