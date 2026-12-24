using FluentAssertions;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// Which halves of a meal a write gave a dose or a time (<see cref="LinkedCopies.Dosed"/>). An edit of a meal restates
/// both, and one it only restated is not sent to the document another app holds it in.
/// </summary>
[Trait("Category", "Unit")]
public class DosedTreatmentRecordsTests
{
    private static readonly DateTime At = new(2026, 9, 30, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Id = Guid.CreateVersion7();

    private static CarbIntake Carbs(string source = "phone") => new() { Id = Id, Timestamp = At, Carbs = 25, DataSource = source };

    private static Bolus Bolus() => new() { Id = Id, Timestamp = At, Insulin = 2 };

    private static async Task<bool> IsDosedAsync<T>(T now, T? before, bool created = false, WriteOrigin origin = WriteOrigin.Live) where T : class
    {
        var copies = new HiddenTreatmentCopies();
        await copies.OnChangedAsync(
            new RecordsChanged([new RecordTypeChange(typeof(T), origin, created ? [now] : [], created ? [] : [now], []) { Vacated = before is null ? [] : [before] }]),
            CancellationToken.None);
        return copies.Take().Dosed.Contains(Id);
    }

    private static T With<T>(T record, Action<T> change)
    {
        change(record);
        return record;
    }

    [Fact]
    public async Task ARestatedHalf_IsNot()
    {
        (await IsDosedAsync(With(Carbs(), c => c.Device = "other"), Carbs())).Should().BeFalse();
        (await IsDosedAsync(With(Bolus(), b => b.Device = "other"), Bolus())).Should().BeFalse();
    }

    [Fact]
    public async Task AChangedDoseOrTime_Is()
    {
        Action<CarbIntake>[] carbs =
        [
            c => c.Carbs = 30, c => c.Timestamp = At.AddMinutes(1), c => c.CarbTime = 5, c => c.AbsorptionTime = 120,
            c => c.FatGrams = 3, c => c.ProteinGrams = 3,
        ];
        foreach (var change in carbs)
            (await IsDosedAsync(With(Carbs(), change), Carbs())).Should().BeTrue();

        Action<Bolus>[] boluses = [b => b.Insulin = 3, b => b.Timestamp = At.AddMinutes(1), b => b.Duration = 30];
        foreach (var change in boluses)
            (await IsDosedAsync(With(Bolus(), change), Bolus())).Should().BeTrue();
    }

    [Fact]
    public async Task ANewHalf_AndOneWhoseEarlierStateIsNotKnown_Are()
    {
        (await IsDosedAsync(Carbs(), null, created: true)).Should().BeTrue();
        (await IsDosedAsync(Carbs(), null)).Should().BeTrue();
        (await IsDosedAsync(Carbs(), null, created: true, WriteOrigin.Backfill)).Should().BeFalse();
    }

    /// <summary>The fat and protein of a connector's foods are served with its carbs, and an edit of the meal sends them back.</summary>
    [Theory]
    [InlineData("glooko-connector", false)]
    [InlineData(DataSources.NightscoutConnector, true)]
    public async Task FatAlone_IsNoChangeOfAConnectorsCarbs(string source, bool dosed) =>
        (await IsDosedAsync(With(Carbs(source), c => c.FatGrams = 12), Carbs(source))).Should().Be(dosed);
}
